using System;
using System.Threading;
using System.Threading.Tasks;
using Timer = System.Timers.Timer;
using _1RM.Service;
using _1RM.View.Utils;
using _1RM.View.Utils.MaskAndPop;
using Stylet;
#if FOR_MICROSOFT_STORE_ONLY
using Shawn.Utils;
using Shawn.Utils.Wpf;
using Shawn.Utils.Wpf.Controls;
#endif

namespace _1RM.View
{
    public class AboutPageViewModel : PopupBase
    {
        private Timer? _checkUpdateTimer;
        private int _checking;

        public AboutPageViewModel()
        {
            StartVersionCheckTimer();
        }

        public void StartVersionCheckTimer()
        {
            if (IoC.Get<ConfigurationService>().General.DoNotCheckNewVersion)
            {
                _checkUpdateTimer?.Stop();
                return;
            }

            if (_checkUpdateTimer == null)
            {
                _checkUpdateTimer = new Timer(TimeSpan.FromHours(1).TotalMilliseconds) { AutoReset = true };
                _checkUpdateTimer.Elapsed += (_, _) => CheckUpdateAsync();
            }
            CheckUpdateAsync();
            _checkUpdateTimer.Stop();
            _checkUpdateTimer.Start();
        }

        ~AboutPageViewModel()
        {
            _checkUpdateTimer?.Stop();
            _checkUpdateTimer?.Dispose();
        }

        public string CurrentVersion => AppVersion.Version;
        public string CurrentVersionDate => AppVersion.BuildDate.IndexOf("+", StringComparison.Ordinal) > 0 ? AppVersion.BuildDate.Substring(0, AppVersion.BuildDate.LastIndexOf("+", StringComparison.Ordinal)) : AppVersion.BuildDate;


        private string _newVersion = "";
        public string NewVersion
        {
            get => _newVersion;
            set => SetAndNotifyIfChanged(ref _newVersion, value);
        }

        private string _newVersionUrl = "";

        public string NewVersionUrl
        {
            get => _newVersionUrl;
            set => SetAndNotifyIfChanged(ref _newVersionUrl, value);
        }

        private bool _isBreakingNewVersion;
        public bool IsBreakingNewVersion
        {
            get => _isBreakingNewVersion;
            set => SetAndNotifyIfChanged(ref _isBreakingNewVersion, value);
        }

        public void CheckUpdateAsync() => _ = CheckForReleaseAsync();

        private async Task CheckForReleaseAsync()
        {
            if (IoC.Get<ConfigurationService>().General.DoNotCheckNewVersion)
            {
                _checkUpdateTimer?.Stop();
                return;
            }
            if (Interlocked.Exchange(ref _checking, 1) != 0) return;
            try
            {
                var result = await RdpSyncReleaseCheck.GetNewerAsync(AppVersion.VersionData,
                    !string.IsNullOrEmpty(AppVersion.PreRelease)).ConfigureAwait(false);
                if (result is null) return;
                Execute.OnUIThreadSync(() =>
                {
                    var settings = IoC.Get<ConfigurationService>();
                    if (settings.General.DoNotCheckNewVersion) return;
                    NewVersion = result.Tag;
                    NewVersionUrl = result.ReleaseUrl;
                    IsBreakingNewVersion = result.IsBreaking;
                    if (IsBreakingNewVersion && result.Version.CompareTo(settings.Engagement.BreakingChangeAlertVersion) > 0)
                        IoC.Get<IWindowManager>().ShowDialog(IoC.Get<BreakingChangeUpdateViewModel>());
                });
            }
            finally { Volatile.Write(ref _checking, 0); }
        }

        private RelayCommand? _cmdClose;
        public RelayCommand CmdClose
        {
            get
            {
                return _cmdClose ??= new RelayCommand((o) =>
                {
                    this.RequestClose();
                });
            }
        }

        private RelayCommand? _cmdUpdate;
        public RelayCommand CmdUpdate
        {
            get
            {
                return _cmdUpdate ??= new RelayCommand((o) =>
                {
                    if (IsBreakingNewVersion)
                    {
                        MaskLayerController.ShowProcessingRing();
                        IoC.Get<IWindowManager>().ShowDialog(IoC.Get<BreakingChangeUpdateViewModel>(), ownerViewModel: IoC.Get<MainWindowViewModel>());
                        MaskLayerController.HideMask();
                    }
                    else
                    {
#if FOR_MICROSOFT_STORE_ONLY
                        HyperlinkHelper.OpenUriBySystem("ms-windows-store://review/?productid=9PNMNF92JNFP");
#else
                        RdpSyncReleaseCheck.OpenReleasePage(NewVersionUrl);
#endif
                    }
                });
            }
        }
    }
}
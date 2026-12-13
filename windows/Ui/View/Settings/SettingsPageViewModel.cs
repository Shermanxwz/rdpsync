using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using _1RM.Model;
using _1RM.Service;
using _1RM.Service.DataSource;
using _1RM.Service.DataSource.DAO;
using _1RM.Utils;
using _1RM.View.Settings.General;

namespace _1RM.View.Settings
{
    public partial class SettingsPageViewModel : NotifyPropertyChangedBaseScreen
    {
        private readonly DataSourceService _dataSourceService;
        private ConfigurationService _configurationService => IoC.Get<ConfigurationService>();
        private readonly GlobalData _appData;

        public SettingsPageViewModel(DataSourceService dataSourceService, GlobalData appData)
        {
            _dataSourceService = dataSourceService;
            _appData = appData;
        }

        protected override void OnViewLoaded()
        {
            RaisePropertyChanged(nameof(IsDarkTheme));
            RaisePropertyChanged(nameof(IsLightTheme));
        }

        private INotifyPropertyChanged? _selectedViewModel;
        public INotifyPropertyChanged SelectedViewModel
        {
            get => _selectedViewModel ??= GeneralSettingViewModel;
            set => SetAndNotifyIfChanged(ref _selectedViewModel, value);
        }

        public void ShowPage(EnumMainWindowPage page)
        {
            CurrentPage = EnumMainWindowPage.SettingsGeneral;
            SelectedViewModel = GeneralSettingViewModel;
            RaisePropertyChanged(nameof(IsDarkTheme));
            RaisePropertyChanged(nameof(IsLightTheme));
        }

        private EnumMainWindowPage _currentPage = EnumMainWindowPage.SettingsGeneral;
        public EnumMainWindowPage CurrentPage
        {
            get => _currentPage;
            private set => SetAndNotifyIfChanged(ref _currentPage, value);
        }

        private Visibility _progressBarVisibility = Visibility.Collapsed;
        public Visibility ProgressBarVisibility
        {
            get => _progressBarVisibility;
            private set => SetAndNotifyIfChanged(ref _progressBarVisibility, value);
        }

        public GeneralSettingViewModel GeneralSettingViewModel => IoC.Get<GeneralSettingViewModel>();

        public bool IsDarkTheme => IoC.TryGet<ThemeService>()?.IsDarkTheme ?? true;
        public bool IsLightTheme => !IsDarkTheme;

        public string DataDirectoryPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RdpSync");

        private void ApplyThemeByName(string targetName)
        {
            var themeSvc = IoC.Get<ThemeService>();
            if (!themeSvc.Themes.TryGetValue(targetName, out var preset))
                return;

            _configurationService.Theme.ThemeName = targetName;
            _configurationService.Theme.PrimaryMidColor = preset.PrimaryMidColor;
            _configurationService.Theme.PrimaryLightColor = preset.PrimaryLightColor;
            _configurationService.Theme.PrimaryDarkColor = preset.PrimaryDarkColor;
            _configurationService.Theme.PrimaryTextColor = preset.PrimaryTextColor;
            _configurationService.Theme.AccentMidColor = preset.AccentMidColor;
            _configurationService.Theme.AccentLightColor = preset.AccentLightColor;
            _configurationService.Theme.AccentDarkColor = preset.AccentDarkColor;
            _configurationService.Theme.AccentTextColor = preset.AccentTextColor;
            _configurationService.Theme.BackgroundColor = preset.BackgroundColor;
            _configurationService.Theme.BackgroundTextColor = preset.BackgroundTextColor;
            themeSvc.ApplyTheme(_configurationService.Theme);
            _configurationService.Save();

            RaisePropertyChanged(nameof(IsDarkTheme));
            RaisePropertyChanged(nameof(IsLightTheme));
            IoC.TryGet<MainWindowViewModel>()?.NotifyThemeStateChanged();
        }

        private RelayCommand? _cmdSelectDarkTheme;
        public RelayCommand CmdSelectDarkTheme => _cmdSelectDarkTheme ??= new RelayCommand(_ => ApplyThemeByName("Dark"));

        private RelayCommand? _cmdSelectLightTheme;
        public RelayCommand CmdSelectLightTheme => _cmdSelectLightTheme ??= new RelayCommand(_ => ApplyThemeByName("Light"));

        private RelayCommand? _cmdOpenDataFolder;
        public RelayCommand CmdOpenDataFolder => _cmdOpenDataFolder ??= new RelayCommand(_ =>
        {
            try
            {
                Directory.CreateDirectory(DataDirectoryPath);
                Process.Start(new ProcessStartInfo
                {
                    FileName = DataDirectoryPath,
                    UseShellExecute = true,
                });
            }
            catch
            {
                // Ignore shell launch errors on headless runners.
            }
        });

        public bool TabHeaderShowIconButton
        {
            get => _configurationService.General.TabHeaderShowIconButton;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.TabHeaderShowIconButton, value))
                {
                    _configurationService.Save();
                }
            }
        }

        public bool TabHeaderShowCloseButton
        {
            get => _configurationService.General.TabHeaderShowCloseButton;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.TabHeaderShowCloseButton, value))
                {
                    _configurationService.Save();
                }
            }
        }

        public bool TabHeaderShowReConnectButton
        {
            get => _configurationService.General.TabHeaderShowReConnectButton;
            set
            {
                if (SetAndNotifyIfChanged(ref _configurationService.General.TabHeaderShowReConnectButton, value))
                {
                    _configurationService.Save();
                }
            }
        }

        private RelayCommand? _cmdSaveAndGoBack;
        public RelayCommand CmdSaveAndGoBack
        {
            get
            {
                return _cmdSaveAndGoBack ??= new RelayCommand(_ =>
                {
                    Task.Factory.StartNew(() =>
                    {
                        _configurationService.Save();
                    });

                    IoC.Get<MainWindowViewModel>().ShowList(false);
                    _selectedViewModel = null;
                });
            }
        }

        private RelayCommand? _cmdShowPage;
        public RelayCommand CmdShowPage
        {
            get
            {
                return _cmdShowPage ??= new RelayCommand(o =>
                {
                    if (o is EnumMainWindowPage page)
                    {
                        ShowPage(page);
                    }
                });
            }
        }
    }
}

using _1RM.Model.Protocol;
using _1RM.Service.Sync;
using _1RM.Model;
using _1RM.Service.DataSource;
using _1RM.Service.DataSource.Model;
using _1RM.Utils;
using _1RM.Utils.Tracing;
using _1RM.View;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using VariableKeywordMatcher.Provider.DirectMatch;
using SetSelfStartingHelper = _1RM.Utils.SetSelfStartingHelper;

namespace _1RM.Service
{
    public class EngagementSettings
    {
        public DateTime InstallTime = DateTime.Today;
        public bool DoNotShowAgain = false;
        public string DoNotShowAgainVersionString = "";
        public DateTime LastRequestRatingsTime = DateTime.MinValue;
        [Newtonsoft.Json.JsonIgnore]
        public Version DoNotShowAgainVersion => LocalReleaseVersion.ParseAcknowledgement(DoNotShowAgainVersionString);


        public string BreakingChangeAlertVersionString = "";
        [Newtonsoft.Json.JsonIgnore]
        public Version BreakingChangeAlertVersion => LocalReleaseVersion.ParseAcknowledgement(BreakingChangeAlertVersionString);
        public int ConnectCount = 0;
    }
    public class GeneralConfig
    {
        #region General
        public string CurrentLanguageCode = "en-us";
        public EnumServerViewStatus ServerViewStatus = EnumServerViewStatus.Card;
        public enum EnumCloseButtonBehavior
        {
            Exit,
            Minimize,
        };
        public bool DoNotCheckNewVersion = false;
        public int CloseButtonBehavior = (int)EnumCloseButtonBehavior.Minimize;
        public bool ConfirmBeforeClosingSession = false;
        public int TerminalFontSize = 14;
        public string FullscreenOrbEdge = "Right";
        public double FullscreenOrbRatio = 0.28;
        public string LastSshPrivateKeyPath = "";
        public Dictionary<string, string> SshHostKeyPaths = new(StringComparer.OrdinalIgnoreCase);
        [DefaultValue(true)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool ShowSessionIconInSessionWindow = true;

        [DefaultValue(true)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool TabHeaderShowIconButton = true;
        [DefaultValue(true)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool TabHeaderShowCloseButton = true;
        [DefaultValue(false)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool TabHeaderShowReConnectButton = false;
        [DefaultValue(false)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool ShowRecentlySessionInTray = false;
        public bool ShowNoteFieldInListView = true;

        public int LogLevel = (int)LocalDiagnostics.Level.Warning;
        #endregion

        // Misc
        //[DefaultValue(true)]
        //[JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        //public bool TabAutoFocusContent= true;

        [DefaultValue(true)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool CopyPortWhenCopyAddress = true;


        [DefaultValue(false)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool TabWindowCloseButtonOnLeft = false;


        [DefaultValue(false)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool TabWindowSetFocusToLocalDesktopOnMouseLeaveRdpWindow = false;

        /// <summary>
        /// DateTime format for file transmit host
        /// 0 = yyyy-MM-dd HH:mm:ss (24H)
        /// 1 = yyyy-MM-dd hh:mm:ss tt (12H)
        /// 2 = HH:mm:ss yyyy-MM-dd (Time first, 24H)
        /// 3 = hh:mm:ss tt yyyy-MM-dd (Time first, 12H)
        /// 4 = MM/dd/yyyy HH:mm:ss (24H)
        /// 5 = MM/dd/yyyy hh:mm:ss tt (12H)
        /// </summary>
        [DefaultValue(0)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public int FileTransmitDateTimeFormat = 0;
    }

    public class LauncherConfig
    {
        public bool LauncherEnabled = false;

#if DEBUG
        public HotkeyModifierKeys HotKeyModifiers = HotkeyModifierKeys.Shift;
#else
        public HotkeyModifierKeys HotKeyModifiers = HotkeyModifierKeys.Alt;
#endif

        public Key HotKeyKey = Key.M;

        public bool ShowNoteFieldInLauncher = true;
        public bool ShowCredentials = true;
        public bool IsMatchingCredentials = true;
        [DefaultValue(true)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool AllowSaveInfoInQuickConnect = true;
    }

    public class KeywordMatchConfig
    {
        /// <summary>
        /// name of the matchers
        /// </summary>
        public List<string> EnabledMatchers = new List<string>();
    }

    //public class DataSourcesConfig
    //{
    //    public SqliteSource LocalDataSource { get; set; } = new SqliteSource()
    //    {
    //        DataSourceName = DataSourceService.LOCAL_DATA_SOURCE_NAME,
    //        Path = "./" + Assert.APP_NAME + ".db"
    //    };
    //    public List<DataSourceBase> AdditionalDataSource { get; set; } = new List<DataSourceBase>();
    //}

    public class ThemeConfig
    {
        public string ThemeName = "Dark";

        public string PrimaryMidColor = "#FF121B1F";
        public string PrimaryLightColor = "#FF1C282D";
        public string PrimaryDarkColor = "#FF172226";
        public string PrimaryTextColor = "#FFE1E9EC";

        public string AccentMidColor = "#FF7DDBC9";
        public string AccentLightColor = "#FFA4F2E2";
        public string AccentDarkColor = "#FF005044";
        public string AccentTextColor = "#FF00382F";

        public string BackgroundColor = "#FF0E1518";
        public string BackgroundTextColor = "#FFE1E9EC";

        public string FontFamily = "Microsoft YaHei";
        public int FontSize = 12;

        #region GetColor
        public System.Windows.Media.Color GetPrimaryMidColor => ColorPalette.HexColorToMediaColor(PrimaryMidColor);
        public System.Windows.Media.Color GetPrimaryLightColor => ColorPalette.HexColorToMediaColor(PrimaryLightColor);
        public System.Windows.Media.Color GetPrimaryDarkColor => ColorPalette.HexColorToMediaColor(PrimaryDarkColor);
        public System.Windows.Media.Color GetPrimaryTextColor => ColorPalette.HexColorToMediaColor(PrimaryTextColor);

        public System.Windows.Media.Color GetAccentMidColor => ColorPalette.HexColorToMediaColor(AccentMidColor);
        public System.Windows.Media.Color GetAccentLightColor => ColorPalette.HexColorToMediaColor(AccentLightColor);
        public System.Windows.Media.Color GetAccentDarkColor => ColorPalette.HexColorToMediaColor(AccentDarkColor);
        public System.Windows.Media.Color GetAccentTextColor => ColorPalette.HexColorToMediaColor(AccentTextColor);

        public System.Windows.Media.Color GetBackgroundColor => ColorPalette.HexColorToMediaColor(BackgroundColor);
        public System.Windows.Media.Color GetBackgroundTextColor => ColorPalette.HexColorToMediaColor(BackgroundTextColor);
        #endregion
    }

    public class RdpDefaultsConfig
    {
        public bool EnableClipboard { get; set; } = true;
        public bool EnableDiskDrives { get; set; } = false;
        public bool EnableRedirectDrivesPlugIn { get; set; } = false;
        public EAudioRedirectionMode AudioRedirectionMode { get; set; } = EAudioRedirectionMode.RedirectToLocal;
        public bool EnableAudioCapture { get; set; } = false;
        public bool EnablePrinters { get; set; } = false;
        public bool EnableRedirectCameras { get; set; } = false;
        public bool EnableSmartCardsAndWinHello { get; set; } = false;
        public bool EnablePorts { get; set; } = false;
        public ERdpFullScreenFlag RdpFullScreenFlag { get; set; } = ERdpFullScreenFlag.EnableFullScreen;
        public bool IsConnWithFullScreen { get; set; } = false;
        public ERdpWindowResizeMode RdpWindowResizeMode { get; set; } = ERdpWindowResizeMode.AutoResize;

        public void ApplyTo(RDP rdp)
        {
            rdp.EnableClipboard = EnableClipboard;
            rdp.EnableDiskDrives = EnableDiskDrives;
            rdp.EnableRedirectDrivesPlugIn = EnableRedirectDrivesPlugIn;
            rdp.AudioRedirectionMode = AudioRedirectionMode;
            rdp.EnableAudioCapture = EnableAudioCapture;
            rdp.EnablePrinters = EnablePrinters;
            rdp.EnableRedirectCameras = EnableRedirectCameras;
            rdp.EnableSmartCardsAndWinHello = EnableSmartCardsAndWinHello;
            rdp.EnablePorts = EnablePorts;
            rdp.RdpFullScreenFlag = RdpFullScreenFlag;
            rdp.IsConnWithFullScreen = IsConnWithFullScreen;
            rdp.RdpWindowResizeMode = RdpWindowResizeMode;
            rdp.IsFullScreenWithConnectionBar = false;
        }

        public void CaptureFrom(RDP rdp)
        {
            EnableClipboard = rdp.EnableClipboard ?? true;
            EnableDiskDrives = rdp.EnableDiskDrives ?? false;
            EnableRedirectDrivesPlugIn = rdp.EnableRedirectDrivesPlugIn ?? false;
            AudioRedirectionMode = rdp.AudioRedirectionMode ?? EAudioRedirectionMode.RedirectToLocal;
            EnableAudioCapture = rdp.EnableAudioCapture ?? false;
            EnablePrinters = rdp.EnablePrinters ?? false;
            EnableRedirectCameras = rdp.EnableRedirectCameras ?? false;
            EnableSmartCardsAndWinHello = rdp.EnableSmartCardsAndWinHello ?? false;
            EnablePorts = rdp.EnablePorts ?? false;
            RdpFullScreenFlag = rdp.RdpFullScreenFlag ?? ERdpFullScreenFlag.EnableFullScreen;
            IsConnWithFullScreen = rdp.IsConnWithFullScreen ?? false;
            RdpWindowResizeMode = rdp.RdpWindowResizeMode ?? ERdpWindowResizeMode.AutoResize;
        }
    }

    public class Configuration
    {
        public GeneralConfig General { get; set; } = new GeneralConfig();
        public LauncherConfig Launcher { get; set; } = new LauncherConfig();
        public KeywordMatchConfig KeywordMatch { get; set; } = new KeywordMatchConfig();
        public int DatabaseCheckPeriod { get; set; } = 10;
        public int DatabaseReconnectPeriod { get; set; } = 60 * 2;

        private string _sqliteDatabasePath = "./" + Assert.APP_NAME + ".db";
        public string SqliteDatabasePath
        {
            get => _sqliteDatabasePath;
            set => _sqliteDatabasePath = value.Replace(Environment.CurrentDirectory, ".");
        }

        public ThemeConfig Theme { get; set; } = new ThemeConfig();
        public WebDavConfig WebDav { get; set; } = new WebDavConfig();
        public RdpDefaultsConfig RdpDefaults { get; set; } = new RdpDefaultsConfig();
        public EngagementSettings Engagement { get; set; } = new EngagementSettings();
        public List<string> PinnedTags { get; set; } = new List<string>();
        public static Configuration? Load(string path)
        {
            var tmp = JsonConvert.DeserializeObject<Configuration>(File.ReadAllText(path));
            tmp?.RegulateTheme();
            return tmp;
        }

        private void RegulateTheme()
        {
            if (string.IsNullOrEmpty(Theme.ThemeName))
                Theme.ThemeName = "Dark";

            if (Theme.FontSize < 10)
                Theme.FontSize = 10;
            if (Theme.FontSize > 20)
                Theme.FontSize = 20;

            var ff = Theme.FontFamily;
            var f = Fonts.SystemFontFamilies.FirstOrDefault(x => string.Equals(x.Source, ff, StringComparison.CurrentCultureIgnoreCase)) ??
                    Fonts.SystemFontFamilies.FirstOrDefault(x => x.Source.EndsWith("YaHei", StringComparison.OrdinalIgnoreCase)) ??
                    Fonts.SystemFontFamilies.First();
            Theme.FontFamily = f.Source;
        }
    }

    public class ConfigurationService
    {
        private readonly KeywordMatchService _keywordMatchService;
        public readonly List<MatchProviderInfo> AvailableMatcherProviders;
        private readonly Configuration _cfg = new Configuration();

        public GeneralConfig General => _cfg.General;
        public LauncherConfig Launcher => _cfg.Launcher;
        public KeywordMatchConfig KeywordMatch => _cfg.KeywordMatch;
        public SqliteSource LocalDataSource { get; } = new SqliteSource("Local");

        public int DatabaseCheckPeriod
        {
            get => _cfg.DatabaseCheckPeriod >= 0 ? (_cfg.DatabaseCheckPeriod > 99 ? 99 : _cfg.DatabaseCheckPeriod) : 0;
            set => _cfg.DatabaseCheckPeriod = value >= 0 ? (value > 99 ? 99 : value) : 0;
        }
        public int DatabaseReconnectPeriod
        {
            get => _cfg.DatabaseReconnectPeriod >= 0 ? (_cfg.DatabaseReconnectPeriod > 60 * 60 ? 60 * 60 : _cfg.DatabaseReconnectPeriod) : 0;
            set => _cfg.DatabaseReconnectPeriod = value >= 0 ? (value > 60 * 60 ? 60 * 60 : value) : 0;
        }

        public ThemeConfig Theme => _cfg.Theme;
        public WebDavConfig WebDav => _cfg.WebDav;
        public RdpDefaultsConfig RdpDefaults => _cfg.RdpDefaults;
        public EngagementSettings Engagement => _cfg.Engagement;
        /// <summary>
        /// Tags that show on the tab bar of the main window
        /// </summary>
        [Obsolete("this property become useless since 20230524, use LocalityService.TagDict instead")]
        public List<string> PinnedTags
        {
            set => _cfg.PinnedTags = value;
            get => _cfg.PinnedTags;
        }


        public List<DataSourceBase> AdditionalDataSource { get; set; } = new List<DataSourceBase>();



        public ConfigurationService(KeywordMatchService keywordMatchService, Configuration? cfg = null, List<DataSourceBase>? additionalDataSource = null)
        {
            if (cfg != null)
                _cfg = cfg;
            if (additionalDataSource != null)
                AdditionalDataSource = additionalDataSource;
            _keywordMatchService = keywordMatchService;
            AvailableMatcherProviders = KeywordMatchService.GetMatchProviderInfos() ?? new List<MatchProviderInfo>();

            LocalDataSource.Path = _cfg.SqliteDatabasePath;
            LocalDataSource.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == nameof(SqliteSource.Path))
                {
                    _cfg.SqliteDatabasePath = LocalDataSource.Path;
                }
            };

            // init matcher
            if (KeywordMatch.EnabledMatchers.Count > 0)
            {
                foreach (var matcherProvider in AvailableMatcherProviders)
                {
                    matcherProvider.Enabled = false;
                }

                foreach (var enabledName in KeywordMatch.EnabledMatchers)
                {
                    var first = AvailableMatcherProviders.FirstOrDefault(x => x.Name == enabledName);
                    if (first != null)
                        first.Enabled = true;
                }
            }
            AvailableMatcherProviders.First(x => x.Name == DirectMatchProvider.GetName()).Enabled = true;
            AvailableMatcherProviders.First(x => x.Name == DirectMatchProvider.GetName()).IsEditable = false;
            KeywordMatch.EnabledMatchers = AvailableMatcherProviders.Where(x => x.Enabled).Select(x => x.Name).ToList();
            _keywordMatchService.Init(KeywordMatch.EnabledMatchers.ToArray());

            // register matcher change event
            foreach (var info in AvailableMatcherProviders)
            {
                info.PropertyChanged += OnMatchProviderChangedHandler;
            }

            // 


            AdditionalDataSource = DataSourceService.AdditionalSourcesLoadFromProfile(AppPathHelper.Instance.ProfileAdditionalDataSourceJsonPath);
            Save();
        }

        private void OnMatchProviderChangedHandler(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MatchProviderInfo.Enabled))
            {
                KeywordMatch.EnabledMatchers = AvailableMatcherProviders.Where(x => x.Enabled).Select(x => x.Name).ToList();
                Save();
                _keywordMatchService.Init(KeywordMatch.EnabledMatchers.ToArray());
            }
        }

        public bool CanSave = true;

        public void Save()
        {
            AdditionalDataSource = AdditionalDataSource.Distinct().ToList();
            if (!CanSave) return;
            lock (this)
            {
                if (!CanSave) return;
                CanSave = false;
                {
                    var fi = new FileInfo(AppPathHelper.Instance.ProfileJsonPath);

                    try
                    {
                        if (fi?.Directory?.Exists == false)
                            fi.Directory.Create();
                    }
                    catch (Exception e)
                    {
                        LocalDiagnostics.Record(LocalDiagnostics.Level.Error, e);
                        return;
                    }

                    FileRetry.Try(() =>
                    {
                        File.WriteAllText(AppPathHelper.Instance.ProfileJsonPath, JsonConvert.SerializeObject(this._cfg, Formatting.Indented), Encoding.UTF8);
                    }, actionOnError: exception => UnifyTracing.Error(exception));
                }

                DataSourceService.AdditionalSourcesSaveToProfile(AppPathHelper.Instance.ProfileAdditionalDataSourceJsonPath, AdditionalDataSource);

                CanSave = true;
            }
        }


        public static void SetSelfStart(bool isInstall)
        {
            SetSelfStartingHelper.SetSelfStart(isInstall, Assert.APP_NAME);
        }

        public static ConfigurationService LoadFromAppPath(KeywordMatchService keywordMatchService)
        {
            var cfg = new Configuration();

            if (File.Exists(AppPathHelper.Instance.ProfileJsonPath))
            {
                var tmp = Configuration.Load(AppPathHelper.Instance.ProfileJsonPath);
                if (tmp != null)
                    cfg = tmp;
            }

            var ads = DataSourceService.AdditionalSourcesLoadFromProfile(AppPathHelper.Instance.ProfileAdditionalDataSourceJsonPath);

            return new ConfigurationService(keywordMatchService, cfg, ads);
        }
    }
}

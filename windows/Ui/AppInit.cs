using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using _1RM.Model;
using _1RM.Service;
using _1RM.Service.DataSource;
using _1RM.Service.DataSource.DAO;
using _1RM.Service.SelfTest;
using _1RM.Utils;
using _1RM.Utils.PuTTY.Model;
using _1RM.Utils.Tracing;
using _1RM.View;
using _1RM.View.ServerView;
using _1RM.View.Settings.General;
using _1RM.View.Utils;
using Shawn.Utils;
using Shawn.Utils.Wpf.FileSystem;

namespace _1RM
{
    public enum ProfileStorage
    {
        AppData,
        Portable
    }

    internal static class AppInitHelper
    {
        public static string? CustomDataDir { get; set; } = null;
        public static bool ForcePortableCli { get; set; } = false;
        public static string? UiSelfTestReportDir { get; set; } = null;

        private static bool WritePermissionCheck(string path, bool isFile, bool alert, bool exitIfError)
        {
            var flag = isFile == false ? IoPermissionHelper.HasWritePermissionOnDir(path) : IoPermissionHelper.HasWritePermissionOnFile(path);
            if (flag)
            {
                var di = new DirectoryInfo(isFile ? new FileInfo(path).DirectoryName! : path);
                if (di.Exists)
                {
                    try
                    {
                        var txt = Path.Combine(di.FullName, $"PermissionCheck_{Guid.NewGuid():N}.txt");
                        File.WriteAllText(txt, "ok");
                        File.Delete(txt);
                    }
                    catch
                    {
                        flag = false;
                    }
                }
            }

            if (!flag)
            {
                if (alert)
                    MessageBoxHelper.ErrorAlert(LanguageServiceObj?.Translate("write permissions alert", path) ?? "write permissions error:" + path);
                if (exitIfError)
                    Environment.Exit(1);
            }
            return flag;
        }

        private static bool CheckAllPathsPermission(AppPathHelper appPathHelper, bool alert = false, bool exitIfError = false)
        {
            var dirPaths = new List<string>
            {
                appPathHelper.BaseDirPath,
                appPathHelper.PuttyDirPath,
                appPathHelper.ProtocolRunnerDirPath,
                appPathHelper.LocalityDirPath,
                appPathHelper.LocalityIconDirPath,
            };
            var filePaths = new List<string>
            {
                appPathHelper.LogFilePath,
                appPathHelper.ProfileJsonPath,
                appPathHelper.ProfileAdditionalDataSourceJsonPath,
                appPathHelper.SqliteDbDefaultPath,
            };

            foreach (var dirPath in dirPaths)
            {
                if (!WritePermissionCheck(dirPath, false, alert, exitIfError))
                    return false;
            }
            foreach (var filePath in filePaths)
            {
                if (!WritePermissionCheck(filePath, true, alert, exitIfError))
                    return false;
            }
            return true;
        }

        public static void Init()
        {
            SimpleLogHelper.WriteLogLevel = SimpleLogHelper.EnumLogLevel.Disabled;
            UnSafeStringEncipher.Init(Assert.STRING_SALT);
            Directory.SetCurrentDirectory(AppDomain.CurrentDomain.BaseDirectory);
            UnifyTracing.Init();
        }

        public static LanguageService? LanguageServiceObj;
        public static KeywordMatchService? KeywordMatchServiceObj;
        public static ConfigurationService? ConfigurationServiceObj;
        public static ThemeService? ThemeServiceObj;
        public static GlobalData GlobalDataObj = null!;

        private static DatabaseStatus _localDataConnectionStatus;

        public static void InitOnStart()
        {
            Debug.Assert(App.ResourceDictionary != null);

            Configuration newConfiguration = new();
            var cultureName = CultureInfo.CurrentCulture.Name.ToLowerInvariant();
            if (cultureName.StartsWith("zh"))
                newConfiguration.General.CurrentLanguageCode = cultureName.Contains("tw") || cultureName.Contains("hk") ? "zh-tw" : "zh-cn";

            LanguageServiceObj = new LanguageService(App.ResourceDictionary!);
            LanguageServiceObj.SetLanguage(newConfiguration.General.CurrentLanguageCode);

            if (!string.IsNullOrWhiteSpace(CustomDataDir))
            {
                var fullCustomDir = Path.GetFullPath(CustomDataDir);
                Directory.CreateDirectory(fullCustomDir);
                AppPathHelper.Instance = new AppPathHelper(fullCustomDir, fullCustomDir);
            }
            else
            {
                var portablePaths = new AppPathHelper(Environment.CurrentDirectory, Environment.CurrentDirectory);
                var appDataBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Assert.APP_NAME);
                var localAppDataBase = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Assert.APP_NAME);
                var appDataPaths = new AppPathHelper(appDataBase, localAppDataBase);

                bool portableExisted = File.Exists(portablePaths.ProfileJsonPath);
                bool forcePortable = ForcePortableCli || File.Exists(AppPathHelper.FORCE_INTO_PORTABLE_MODE);
                bool forceAppData = !ForcePortableCli && File.Exists(AppPathHelper.FORCE_INTO_APPDATA_MODE);

                ProfileStorage selectedMode;
                if (forceAppData)
                {
                    selectedMode = ProfileStorage.AppData;
                }
                else if ((forcePortable || portableExisted) && CheckAllPathsPermission(portablePaths, false, false))
                {
                    selectedMode = ProfileStorage.Portable;
                }
                else
                {
                    // Clean zero-modal first launch into AppData (matching modern desktop apps)
                    selectedMode = ProfileStorage.AppData;
                }

                AppPathHelper.Instance = selectedMode == ProfileStorage.Portable ? portablePaths : appDataPaths;
            }

            {
                var paths = AppPathHelper.Instance;
                AppPathHelper.CreateDirIfNotExist(paths.BaseDirPath, false);
                AppPathHelper.CreateDirIfNotExist(paths.ProtocolRunnerDirPath, false);
                AppPathHelper.CreateDirIfNotExist(paths.ProfileJsonPath, true);
                AppPathHelper.CreateDirIfNotExist(paths.LogFilePath, true);
                AppPathHelper.CreateDirIfNotExist(paths.SqliteDbDefaultPath, true);
                AppPathHelper.CreateDirIfNotExist(paths.PuttyDirPath, false);
                AppPathHelper.CreateDirIfNotExist(paths.LocalityDirPath, false);
                AppPathHelper.CreateDirIfNotExist(paths.LocalityIconDirPath, false);
                CheckAllPathsPermission(paths, alert: string.IsNullOrWhiteSpace(UiSelfTestReportDir), exitIfError: true);
            }

            SimpleLogHelper.WriteLogLevel = SimpleLogHelper.EnumLogLevel.Info;
            SimpleLogHelper.PrintLogLevel = SimpleLogHelper.EnumLogLevel.Debug;
            SimpleLogHelper.LogFileName = AppPathHelper.Instance.LogFilePath;

            KeywordMatchServiceObj = new KeywordMatchService();
            try
            {
                if (File.Exists(AppPathHelper.Instance.ProfileJsonPath))
                {
                    ConfigurationServiceObj = ConfigurationService.LoadFromAppPath(KeywordMatchServiceObj);
                }
                else
                {
                    newConfiguration.SqliteDatabasePath = AppPathHelper.Instance.SqliteDbDefaultPath;
                    ConfigurationServiceObj = new ConfigurationService(KeywordMatchServiceObj, newConfiguration);
                }
            }
            catch (Exception e)
            {
                SimpleLogHelper.Error(e);
                newConfiguration.SqliteDatabasePath = AppPathHelper.Instance.SqliteDbDefaultPath;
                ConfigurationServiceObj = new ConfigurationService(KeywordMatchServiceObj, newConfiguration);
            }

            SimpleLogHelper.WriteLogLevel = (SimpleLogHelper.EnumLogLevel)ConfigurationServiceObj.General.LogLevel;

            if (string.IsNullOrWhiteSpace(ConfigurationServiceObj.LocalDataSource.Path))
            {
                ConfigurationServiceObj.LocalDataSource.Path = AppPathHelper.Instance.SqliteDbDefaultPath;
            }

            ThemeServiceObj = new ThemeService(App.ResourceDictionary!, ConfigurationServiceObj.Theme);
            GlobalDataObj = new GlobalData(ConfigurationServiceObj);
        }

        public static void InitOnConfigure()
        {
            IoC.Get<LanguageService>().SetLanguage(IoC.Get<ConfigurationService>().General.CurrentLanguageCode);

            var dataSourceService = IoC.Get<DataSourceService>();
            GlobalDataObj.SetDataSourceService(dataSourceService);

            {
                var local = ConfigurationServiceObj!.LocalDataSource;
                if (string.IsNullOrWhiteSpace(local.Path))
                    local.Path = AppPathHelper.Instance.SqliteDbDefaultPath;
                var fi = new FileInfo(local.Path);
                try
                {
                    if (fi.Directory?.Exists == false)
                        fi.Directory.Create();
                }
                catch (Exception e)
                {
                    SimpleLogHelper.Error(e);
                }

                _localDataConnectionStatus = dataSourceService.InitLocalDataSource(local);
            }

            IoC.Get<SessionControlService>();
            IoC.Get<MainWindowViewModel>();
        }

        public static void InitOnLaunch()
        {
            IoC.Get<GlobalData>().ReloadAll(true);
            if (ConfigurationServiceObj?.General.ShowRecentlySessionInTray != false)
                IoC.Get<TaskTrayService>().ReloadTaskTrayContextMenu();

            KittyConfig.CleanUpOldConfig();
            PuttyConfig.CleanUpOldConfig();

            var mvm = IoC.Get<MainWindowViewModel>();
            if (!AppStartupHelper.IsStartMinimized || _localDataConnectionStatus.Status != EnumDatabaseStatus.OK)
            {
                if (_localDataConnectionStatus.Status != EnumDatabaseStatus.OK)
                {
                    string error = _localDataConnectionStatus.GetErrorMessage;
                    mvm.OnMainWindowViewLoaded += () =>
                    {
                        mvm.ShowMe(goPage: EnumMainWindowPage.SettingsData);
                        if (string.IsNullOrWhiteSpace(UiSelfTestReportDir))
                            MessageBoxHelper.ErrorAlert(error);
                    };
                }
                mvm.ShowMe();
            }

            foreach (var ds in ConfigurationServiceObj!.AdditionalDataSource)
            {
                IoC.Get<DataSourceService>().AddOrUpdateDataSource(ds, connectTimeOutSeconds: 0, doReload: false);
            }

            IoC.Get<ServerListPageViewModel>().VmServerListDummyNode();
            GlobalDataObj.StartTick();
            IoC.Get<ServerListPageViewModel>().CmdRefreshDataSource.Execute();

            AppStartupHelper.ProcessWhenDataLoaded(IoC.Get<GeneralSettingViewModel>());
            if (ConfigurationServiceObj.General.ShowRecentlySessionInTray)
                IoC.Get<TaskTrayService>().ReloadTaskTrayContextMenu();
            if (string.IsNullOrWhiteSpace(UiSelfTestReportDir))
            {
                IoC.Get<LauncherWindowViewModel>().SetHotKey();
            }
            else
            {
                _ = UiSelfTestRunner.RunAsync(UiSelfTestReportDir);
            }
        }
    }
}

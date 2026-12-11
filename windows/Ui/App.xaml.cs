using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using _1RM.Service;

namespace _1RM
{
    static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            var remainingArgs = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (string.Equals(arg, "--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    AppInitHelper.CustomDataDir = args[++i];
                }
                else if (arg.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
                {
                    AppInitHelper.CustomDataDir = arg.Substring("--data-dir=".Length);
                }
                else if (string.Equals(arg, "--portable", StringComparison.OrdinalIgnoreCase))
                {
                    AppInitHelper.ForcePortableCli = true;
                }
                else if (string.Equals(arg, "--ui-self-test", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    AppInitHelper.UiSelfTestReportDir = args[++i];
                }
                else if (arg.StartsWith("--ui-self-test=", StringComparison.OrdinalIgnoreCase))
                {
                    AppInitHelper.UiSelfTestReportDir = arg.Substring("--ui-self-test=".Length);
                }
                else
                {
                    remainingArgs.Add(arg);
                }
            }

            if (string.IsNullOrWhiteSpace(AppInitHelper.CustomDataDir))
            {
                var envDir = Environment.GetEnvironmentVariable("RDPSYNC_DATA_DIR");
                if (!string.IsNullOrWhiteSpace(envDir))
                    AppInitHelper.CustomDataDir = envDir;
            }
            if (!AppInitHelper.ForcePortableCli)
            {
                var envPortable = Environment.GetEnvironmentVariable("RDPSYNC_PORTABLE");
                if (string.Equals(envPortable, "1", StringComparison.OrdinalIgnoreCase) || string.Equals(envPortable, "true", StringComparison.OrdinalIgnoreCase))
                    AppInitHelper.ForcePortableCli = true;
            }

            AppInitHelper.Init();
            AppStartupHelper.Init(remainingArgs);
            var application = new App();
            application.InitializeComponent();
            application.Run();
        }
    }

    public partial class App : Application
    {
        public static ResourceDictionary? ResourceDictionary { get; private set; } = null;

        protected override void OnStartup(StartupEventArgs e)
        {
            ResourceDictionary = this.Resources;
            base.OnStartup(e);

            try
            {
                var sri = Application.GetResourceStream(new Uri("pack://application:,,,/Resources/dummy.wav"));
                if (sri != null)
                {
                    using var s = sri.Stream;
                    System.Media.SoundPlayer player = new System.Media.SoundPlayer(s);
                    player.Load();
                    player.Play();
                }
            }
            catch (Exception)
            {
                // ignored
            }
        }

        public static bool ExitingFlag = false;
        public static void Close(int exitCode = 0)
        {
            ExitingFlag = true;
            Task.Factory.StartNew(() =>
            {
                Thread.Sleep(3 * 1000);
                Environment.Exit(exitCode);
            });
            Application.Current.Dispatcher.Invoke(() =>
            {
                Application.Current.Shutdown(exitCode);
            });
        }
    }
}

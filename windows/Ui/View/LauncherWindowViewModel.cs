using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using _1RM.Service;
using _1RM.Utils;
using _1RM.Utils.Tracing;
using Stylet;
using _1RM.View.Launcher;


namespace _1RM.View
{
    public class LauncherWindowViewModel : NotifyPropertyChangedBaseScreen
    {
        public const double LAUNCHER_LIST_AREA_WIDTH = 400;
        public const double LAUNCHER_GRID_KEYWORD_HEIGHT = 46;
        public const double LAUNCHER_SERVER_LIST_ITEM_HEIGHT = 40;
        public const double LAUNCHER_ACTION_LIST_ITEM_HEIGHT = 34;
        public const double LAUNCHER_OUTLINE_CORNER_RADIUS = 8;
        public static readonly CornerRadius LauncherOutlineCornerRadiusObj = new CornerRadius(LAUNCHER_OUTLINE_CORNER_RADIUS, LAUNCHER_OUTLINE_CORNER_RADIUS, LAUNCHER_OUTLINE_CORNER_RADIUS, LAUNCHER_OUTLINE_CORNER_RADIUS);


        public const int MAX_SERVER_COUNT = 8;
        public const double MAX_SELECTION_HEIGHT = LauncherWindowViewModel.LAUNCHER_SERVER_LIST_ITEM_HEIGHT * MAX_SERVER_COUNT;
        public const double MAX_WINDOW_HEIGHT = LauncherWindowViewModel.LAUNCHER_GRID_KEYWORD_HEIGHT + MAX_SELECTION_HEIGHT;

        private Visibility _serverSelectionsViewVisibility = Visibility.Visible;
        public Visibility ServerSelectionsViewVisibility
        {
            get => _serverSelectionsViewVisibility;
            set => SetAndNotifyIfChanged(ref _serverSelectionsViewVisibility, value);
        }

        public ServerSelectionsViewModel ServerSelectionsViewModel { get; }
        public QuickConnectionViewModel QuickConnectionViewModel { get; }
        private readonly ConfigurationService _configurationService;

        // Event handler delegates to prevent memory leaks
        private EventHandler? _deactivatedHandler;
        private KeyEventHandler? _keyDownHandler;
        private bool _isLauncherVisible;
        public bool IsLauncherVisible => System.Threading.Volatile.Read(ref _isLauncherVisible);

        #region properties


        private double _gridMainHeight;
        public double GridMainHeight
        {
            get => _gridMainHeight;
            set
            {
                if (SetAndNotifyIfChanged(ref _gridMainHeight, value))
                {
                    GridMainClip = new RectangleGeometry(new Rect(new Size(LAUNCHER_LIST_AREA_WIDTH, GridMainHeight)), LAUNCHER_OUTLINE_CORNER_RADIUS, LAUNCHER_OUTLINE_CORNER_RADIUS);
                }
            }
        }


        private RectangleGeometry? _gridMainClip = null;
        public RectangleGeometry? GridMainClip
        {
            get => _gridMainClip;
            set => SetAndNotifyIfChanged(ref _gridMainClip, value);
        }


        public double GridNoteHeight { get; }

        private double _noteWidth = 500;

        public double NoteWidth
        {
            get => _noteWidth;
            private set => SetAndNotifyIfChanged(ref _noteWidth, value);
        }

        #endregion

        public LauncherWindowViewModel(ServerSelectionsViewModel serverSelectionsViewModel, QuickConnectionViewModel quickConnectionViewModel, ConfigurationService configurationService)
        {
            ServerSelectionsViewModel = serverSelectionsViewModel;
            QuickConnectionViewModel = quickConnectionViewModel;
            _configurationService = configurationService;
            GridNoteHeight = MAX_WINDOW_HEIGHT;
        }

        protected override void OnViewLoaded()
        {
            HideMe();
            if (this.View is not LauncherWindowView {IsClosing: false} window) return;
            ServerSelectionsViewVisibility = Visibility.Visible;
            ReSetWindowHeight();
        }

        public void SetHotKey()
        {
            if (this.View is LauncherWindowView { IsClosing: false } window)
            {
                Execute.OnUIThreadSync(() =>
                {
                    // Unsubscribe from previous event handlers to prevent memory leaks
                    if (_deactivatedHandler != null)
                        window.Deactivated -= _deactivatedHandler;
                    if (_keyDownHandler != null)
                        window.KeyDown -= _keyDownHandler;

                    SetHotKey(_configurationService.Launcher.LauncherEnabled,
                        _configurationService.Launcher.HotKeyModifiers, _configurationService.Launcher.HotKeyKey);

                    // Create and subscribe new event handlers
                    _deactivatedHandler = (s, a) => { HideMe(); };
                    _keyDownHandler = (s, a) => { if (a.Key == Key.Escape) HideMe(); };

                    window.Deactivated += _deactivatedHandler;
                    window.KeyDown += _keyDownHandler;

                    ServerSelectionsViewModel.CalcNoteFieldVisibility();
                });
            }
        }


        public void ReSetWindowHeight()
        {
            if (IoC.TryGet<LauncherWindowView>()?.IsClosing != false) return;
            Execute.OnUIThread(() =>
            {
                var height = ServerSelectionsViewVisibility == Visibility.Visible ? ServerSelectionsViewModel.ReCalcGridMainHeight() : QuickConnectionViewModel.ReCalcGridMainHeight();
                GridMainHeight = height;
            });
        }


        public void ShowMe()
        {
            if (this.View is LauncherWindowView { IsClosing: false } window)
            {
                LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                if (IoC.Get<MainWindowViewModel>().TopLevelViewModel != null) return;
                if (IoC.Get<ConfigurationService>().Launcher.LauncherEnabled == false) return;

                lock (this)
                {
                    //if (window.Visibility != Visibility.Visible)
                    //{
                    //    MsAppCenterHelper.TraceView(nameof(LauncherWindowView), true);
                    //}
                    window.WindowState = WindowState.Normal;
                    QuickConnectionViewModel.SelectedProtocol = QuickConnectionViewModel.Protocols.First();
                    ReSetWindowHeight();

                    // show position
                    var p = DisplayArea.GetMouseSystemPosition();
                    var screenEx = DisplayArea.GetCurrentScreenBySystemPosition(p);
                    window.Top = screenEx.VirtualWorkingAreaCenter.Y - GridMainHeight / 2 - 40; // 40: margin of BorderMainContent
                    window.Left = screenEx.VirtualWorkingAreaCenter.X - window.BorderMainContent.ActualWidth / 2;

                    var noteWidth = (screenEx.VirtualWorkingArea.Width - window.BorderMainContent.ActualWidth - 100) / 2;
                    if (noteWidth < 100)
                        noteWidth = 100;
                    NoteWidth = Math.Min(noteWidth, NoteWidth);

                    window.Show();
                    window.Visibility = Visibility.Visible;
                    System.Threading.Volatile.Write(ref _isLauncherVisible, true);
                    window.Activate();
                    window.Topmost = true; // important
                    window.Topmost = false; // important
                    window.Topmost = true; // important
                    window.Focus(); // important
                    ServerSelectionsViewModel.Show();
                }
            }
            else if (this.View is not LauncherWindowView)
            {
                IoC.Get<IWindowManager>().ShowWindow(this);
            }
        }


        public void HideMe()
        {
            if (this.View is not LauncherWindowView {IsClosing: false} window) return;
            lock (this)
            {
                Execute.OnUIThread(() =>
                {
                    //if (window.Visibility == Visibility.Visible)
                    //{
                    //    MsAppCenterHelper.TraceView(nameof(LauncherWindowView), false);
                    //}
                    window.Hide();
                    System.Threading.Volatile.Write(ref _isLauncherVisible, false);
                    QuickConnectionViewModel.Filter = "";
                    QuickConnectionViewModel.Show();
                    ServerSelectionsViewModel.Show();
                    // After startup and initalizing our application and when closing our window and minimize the application to tray we free memory with the following line:
                    try
                    {
                        System.Diagnostics.Process.GetCurrentProcess().MinWorkingSet = System.Diagnostics.Process.GetCurrentProcess().MinWorkingSet;
                    }
                    catch { }
                });
            }
        }


        public bool SetHotKey(bool launcherEnabled, HotkeyModifierKeys hotKeyModifierKeys, Key hotKeyKey)
        {
            if (this.View is not LauncherWindowView window) return false;
            DesktopHotKeys.Instance.Unregist(window);
            if (launcherEnabled == false)
                return false;
            var r = DesktopHotKeys.Instance.Register(window, (uint)hotKeyModifierKeys, hotKeyKey, this.ShowMe);
            switch (r.Item1)
            {
                case DesktopHotKeys.RetCode.Success:
                    return true;
                case DesktopHotKeys.RetCode.ERROR_HOTKEY_NOT_REGISTERED:
                {
                    var msg = $"{IoC.Translate("hotkey_registered_fail")}: {r.Item2}";
                    LocalDiagnostics.Record(LocalDiagnostics.Level.Warning);
                    MessageBoxHelper.Warning(msg);
                    break;
                }
                case DesktopHotKeys.RetCode.ERROR_HOTKEY_ALREADY_REGISTERED:
                {
                    var msg = $"{IoC.Translate("hotkey_already_registered")}: {r.Item2}";
                    LocalDiagnostics.Record(LocalDiagnostics.Level.Warning);
                    MessageBoxHelper.Warning(msg);
                    break;
                }
                default:
                {
                    var msg = $"Failed to register hotkey {hotKeyModifierKeys} + {hotKeyKey}, error code: {r.Item1}";
                    LocalDiagnostics.Record(LocalDiagnostics.Level.Warning);
                    MessageBoxHelper.Warning(msg);
                    UnifyTracing.Error(new Exception(msg));
                    break;
                }
            }
            return false;
        }

        public void ToggleQuickConnection()
        {
            if (ServerSelectionsViewVisibility == Visibility.Collapsed)
            {
                ServerSelectionsViewModel.Show();
            }
            else
            {
                QuickConnectionViewModel.Show();
            }
            ServerSelectionsViewModel.CalcNoteFieldVisibility();
            ReSetWindowHeight();
        }
    }
}
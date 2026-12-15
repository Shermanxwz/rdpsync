using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using _1RM.Model.Protocol.Base;
using _1RM.Service;
using _1RM.Service.Locality;
using _1RM.Utils;
using Stylet;
using System.Diagnostics;
using System.Linq;
using _1RM.View.Host.ProtocolHosts;

namespace _1RM.View.Host
{
    public partial class TabWindowView
    {
        public const double TITLE_BAR_HEIGHT = 30;

        public static readonly DependencyProperty CaptionButtonWidthProperty = DependencyProperty.Register(
            nameof(CaptionButtonWidth), typeof(double), typeof(TabWindowView), new PropertyMetadata(45d));
        public static readonly DependencyProperty CaptionGroupWidthProperty = DependencyProperty.Register(
            nameof(CaptionGroupWidth), typeof(double), typeof(TabWindowView), new PropertyMetadata(140d));
        public static readonly DependencyProperty TabWidthLimitProperty = DependencyProperty.Register(
            nameof(TabWidthLimit), typeof(double), typeof(TabWindowView), new PropertyMetadata(300d));
        public double CaptionButtonWidth => (double)GetValue(CaptionButtonWidthProperty);
        public double CaptionGroupWidth => (double)GetValue(CaptionGroupWidthProperty);
        public double TabWidthLimit => (double)GetValue(TabWidthLimitProperty);
        private bool _revealQueued;

        internal void UpdateHeaderLayout()
        {
            if (!IsLoaded || Vm == null) return;
            var button = ActualWidth < 420 ? 26d : ActualWidth < 620 ? 34d : 45d;
            var many = Vm.Items.Count > 1;
            // Both title bar placements reserve the same space for the window buttons.
            SetValue(CaptionButtonWidthProperty, button);
            SetValue(CaptionGroupWidthProperty, button * 3 + 5);
            var available = ActualWidth - (many ? 5 : 4) * button - 5 - 30 - 25 - (many ? 24 : 0) - 12;
            SetValue(TabWidthLimitProperty, Math.Clamp(Math.Floor(available), 70, 320));
            if (_revealQueued) return;
            _revealQueued = true;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                _revealQueued = false;
                if (!IsLoaded || Vm.SelectedItem == null) return;
                var headers = TabablzControl.Template?.FindName("PART_HeaderItemsControl", TabablzControl) as ItemsControl;
                if (headers?.ItemContainerGenerator.ContainerFromItem(Vm.SelectedItem) is FrameworkElement item)
                    item.BringIntoView();
            }));
        }

        private void OpenTabList(object sender, RoutedEventArgs args)
        {
            if (sender is not Button button) return;
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var tab in Vm.Items)
            {
                var entry = new MenuItem { Header = new TextBlock { Text = tab.DisplayName,
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 320 }, IsChecked = tab == Vm.SelectedItem };
                entry.Click += (_, _) => { if (Vm.Items.Contains(tab)) Vm.SelectedItem = tab; };
                menu.Items.Add(entry);
            }
            menu.IsOpen = true;
        }

        protected readonly TabWindowViewModel Vm;
        public string Token => Vm.Token;

        private IntPtr _myHandle = IntPtr.Zero;
        private System.Windows.Interop.HwndSource? _hwndSource;
        private System.Windows.Interop.HwndSourceHook? _wndProcHook;



        private string? _activeSizeKey;
        private string? _dragKey;
        private Size _dragStart;
        private bool _restoreAfterMaximize;

        public TabWindowView() : this(null) { }

        internal TabWindowView(ProtocolBase? initialDevice)
        {
            InitializeComponent();
            Vm = new TabWindowViewModel(this);
            DataContext = Vm;

            this.MinWidth = this.MinHeight = 300;
            this.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            this.WindowStyle = WindowStyle.SingleBorderWindow;

            SizeChanged += (_, _) => UpdateHeaderLayout();
            Focusable = true;
            this.Loaded += (_, _) =>
            {
                RestoreDeviceSize(initialDevice ?? Vm.SelectedItem?.Content.ProtocolServer, initial: true);
                initialDevice = null;
                UpdateHeaderLayout();
                TimerInitOnLoaded();
                _myHandle = new WindowInteropHelper(this).Handle;
                Keyboard.Focus(this);

                _hwndSource = System.Windows.Interop.HwndSource.FromHwnd(_myHandle);
                _wndProcHook = new System.Windows.Interop.HwndSourceHook(AdditionalWndProc);
                _hwndSource?.AddHook(_wndProcHook);

                // remember window pos when size changed
                OnDragEnd += () =>
                {
                    IoC.Get<LocalityService>().TabWindowTop = this.Top;
                    IoC.Get<LocalityService>().TabWindowLeft = this.Left;
                    RunForIntegrate();
                };


                StateChanged += delegate
                {
                    if (this.WindowState == WindowState.Minimized)
                    {
                        Vm?.SelectedItem?.Content?.ToggleAutoResize(false);
                        return;
                    }

                    if (Vm.SelectedItem?.Content.CanResizeNow() != true)
                    {
                        return;
                    }
                    Vm?.SelectedItem?.Content?.ToggleAutoResize(true);
                    if (WindowState == WindowState.Normal && _restoreAfterMaximize)
                        RestoreDeviceSize(Vm.SelectedItem?.Content.ProtocolServer);
                    LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                };


                Closing += (_, args) =>
                {
                    if (this.GetViewModel().Items.Count > 0
                        && App.ExitingFlag == false
                        && IoC.Get<ConfigurationService>().General.ConfirmBeforeClosingSession == true
                        && false == MessageBoxHelper.Confirm(IoC.Translate("Are you sure you want to close the connection?"), ownerViewModel: Vm))
                    {
                        args.Cancel = true;
                    }
                };


                Closed += (_, _) =>
                {
                    _hwndSource?.RemoveHook(_wndProcHook);
                    TimerDispose();
                    try
                    {
                        var ids = Vm.Items.Select(x => x.Content.ConnectionId).ToArray();
                        if (ids.Length > 0)
                        {
                            IoC.Get<SessionControlService>().CloseProtocolHostAsync(ids);
                        }
                        Vm?.Dispose();
                    }
                    finally
                    {
                        DataContext = null;
                        System.Diagnostics.Process.GetCurrentProcess().MinWorkingSet = System.Diagnostics.Process.GetCurrentProcess().MinWorkingSet;
                    }
                };


                this.Activated += (_, _) =>
                {
                    this.StopFlashingWindow();
                    // Ensure taskbar icon is visible when window is activated (fixes Win11 issue where taskbar icon disappears when window loses focus)
                    this.ShowInTaskbar = true;
                };

            };
        }

        private IntPtr AdditionalWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232;
            if (msg == WM_ENTERSIZEMOVE)
            {
                _dragKey = WindowState == WindowState.Normal ? _activeSizeKey : null;
                _dragStart = RenderSize;
            }
            if (msg == WM_EXITSIZEMOVE)
            {
                // Ignore moves, maximize/restore, display changes, programmatic resizes and tab swaps.
                if (_dragKey != null && _dragKey == _activeSizeKey && WindowState == WindowState.Normal &&
                    _dragStart != RenderSize)
                    IoC.Get<LocalityService>().RememberSessionWindow(_dragKey, RenderSize);
                _dragKey = null;
            }
            const int WM_GETICON = 0x007F;
            const int ICON_BIG = 1;
            const int ICON_SMALL = 0;
            // const int ICON_SMALL2 = 2;

            if (msg == WM_GETICON)
            {
                // Abort the GETICON message under certain conditions to
                // prevent the Windows 10 Volume Mixer from picking up the
                // session icons. Not an elegant way, but it works.

                // Experiments confirmed that the following items display
                // session icon as before (as expected).
                //   This tab, Taskbar, Alt+Tab, Win+Tab, Task Manager

                int size = wParam.ToInt32();
                int dpi = lParam.ToInt32();
                if (dpi == 0 && (size == ICON_SMALL || size == ICON_BIG))
                {
                    handled = true;  // Abort
                }
            }
            return IntPtr.Zero;
        }

        internal void RestoreDeviceSize(ProtocolBase? device, bool initial = false)
        {
            if (!initial && !IsLoaded) return;
            var key = SessionWindowSizes.Key(device);
            if (!initial && key == _activeSizeKey && !_restoreAfterMaximize) return;
            _activeSizeKey = key;
            _dragKey = null;
            _restoreAfterMaximize = WindowState != WindowState.Normal;
            if (_restoreAfterMaximize || (!initial && key == null)) return;

            var settings = IoC.Get<LocalityService>();
            var area = DisplayArea.GetCurrentScreen(initial ? null : this).VirtualWorkingArea;
            var size = settings.SessionWindowSize(key, area.Size, device is ScrcpyProtocolAdapter);
            var left = initial ? settings.TabWindowLeft : Left;
            var top = initial ? settings.TabWindowTop : Top;
            if (initial) WindowStartupLocation = WindowStartupLocation.Manual;
            Width = size.Width;
            Height = size.Height;
            if (!double.IsFinite(left) || !double.IsFinite(top) || (left == -1 && top == -1) ||
                left >= area.Right || left + Width <= area.Left || top < area.Top || top >= area.Bottom)
            {
                left = area.X + (area.Width - Width) / 2;
                top = area.Y + (area.Height - Height) / 2;
            }
            Left = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - Width));
            Top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - Height));
        }

        protected virtual void TabablzControl_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Vm?.SelectedItem?.Content != null)
            {
                UpdateHeaderLayout();
                this.Icon = IoC.Get<ConfigurationService>().General.ShowSessionIconInSessionWindow ?
                    Vm.SelectedItem.Content.ProtocolServer.IconImg : null;
            }
        }

        public TabWindowViewModel GetViewModel()
        {
            return Vm;
        }

        public Size GetTabContentSize(bool withoutBorderColor)
        {
            var size = new Size(800, 600);
            Execute.OnUIThreadSync(() =>
            {
                if (!this.IsLoaded || TabablzControl == null) return;
                Debug.Assert(this.Resources["TabContentBorderWithColor"] != null);
                Debug.Assert(this.Resources["TabContentBorderWithOutColor"] != null);
                var tabContentBorderWithColor = (Thickness)this.Resources["TabContentBorderWithColor"];
                var tabContentBorderWithOutColor = (Thickness)this.Resources["TabContentBorderWithOutColor"];

                var screenEx = DisplayArea.GetCurrentScreen(this);
                double actualWidth = TabablzControl.ActualWidth;
                double actualHeight = this.WindowState == WindowState.Maximized ? screenEx.VirtualWorkingArea.Height : TabablzControl.ActualHeight;
                double border1 = withoutBorderColor ? tabContentBorderWithOutColor.Left + tabContentBorderWithOutColor.Right : tabContentBorderWithColor.Left + tabContentBorderWithColor.Right;
                double border2 = withoutBorderColor ? tabContentBorderWithOutColor.Top + tabContentBorderWithOutColor.Bottom : tabContentBorderWithColor.Top + tabContentBorderWithColor.Bottom;
                size.Width = actualWidth - border1;
                size.Height = actualHeight - TITLE_BAR_HEIGHT - border2;
            });
            return size;
        }



        /// <summary>
        /// double click title bar to Maximized
        /// </summary>
        public override void WinTitleBar_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                if (Vm.SelectedItem?.Content.CanResizeNow() == false)
                    return;
            }
            base.WinTitleBar_OnPreviewMouseDown(sender, e);
        }



        private void TabablzControl_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var t = sender.GetType();
            LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
            // focus to be on the integrated exe after clicking on the WPF window.
            RunForIntegrate();
        }
    }
}

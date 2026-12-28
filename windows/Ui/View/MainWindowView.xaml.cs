using System.ComponentModel;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using _1RM.Service;
using _1RM.Service.Locality;
using _1RM.Utils;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TextBox = System.Windows.Controls.TextBox;

namespace _1RM.View
{
    public partial class MainWindowView : AppChromeWindow
    {
        public MainWindowViewModel Vm { get; }
        private readonly ConfigurationService _configurationService;

        public MainWindowView(MainWindowViewModel vm, LocalityService localityService, ConfigurationService configurationService)
        {
            InitializeComponent();
            Vm = vm;
            _configurationService = configurationService;
            this.DataContext = Vm;
            PropertyChangedEventManager.AddHandler(Vm, OnWebDavPasswordChanged, nameof(Vm.WebDavEditPassword));
            PropertyChangedEventManager.AddHandler(Vm, OnSshPasswordChanged, nameof(Vm.SshEditPassword));
            PropertyChangedEventManager.AddHandler(Vm, OnSshKeyPassphraseChanged, nameof(Vm.SshEditKeyPassphrase));
            Title = Assert.APP_DISPLAY_NAME;

            this.Width = localityService.MainWindowWidth;
            this.Height = localityService.MainWindowHeight;
            this.WindowState = localityService.MainWindowState;

            this.SizeChanged += (sender, args) =>
            {
                if (this.WindowState == WindowState.Normal)
                {
                    localityService.MainWindowState = this.WindowState;
                    localityService.MainWindowHeight = this.Height;
                    localityService.MainWindowWidth = this.Width;
                }
            };

            this.LocationChanged += (sender, args) =>
            {
                localityService.MainWindowTop = this.Top;
                localityService.MainWindowLeft = this.Left;
            };

            this.StateChanged += (sender, args) =>
            {
                localityService.MainWindowState = this.WindowState;
            };

            WinTitleBar.PreviewMouseDown += WinTitleBar_OnPreviewMouseDown;
            WinTitleBar.PreviewMouseMove += WinTitleBar_OnPreviewMouseMove;

            if (double.IsNaN(localityService.MainWindowTop) || double.IsNaN(localityService.MainWindowLeft)
                || localityService.MainWindowTop < SystemParameters.VirtualScreenTop
                || localityService.MainWindowTop + this.Height > SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight
                || localityService.MainWindowLeft < SystemParameters.VirtualScreenLeft
                || localityService.MainWindowLeft + this.Width > SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth)
            {
                ResetLocation();
            }
            else
            {
                this.Top = localityService.MainWindowTop;
                this.Left = localityService.MainWindowLeft;
            }

            // Clean close behavior — zero RequestRatingView nag popups!
            BtnClose.Click += (sender, args) =>
            {
                vm.HideMe();
#if DEBUG
                App.Close();
#else
                if (IoC.Get<ConfigurationService>().General.CloseButtonBehavior == (int)GeneralConfig.EnumCloseButtonBehavior.Exit)
                {
                    App.Close();
                }
#endif
            };

            BtnMaximize.Click += (sender, args) => this.WindowState = (this.WindowState == WindowState.Normal) ? WindowState.Maximized : WindowState.Normal;
            BtnMinimize.Click += (sender, args) => { this.WindowState = WindowState.Minimized; };
        }

        private Point _cardPressPoint;
        private object? _draggingCard;
        private bool SortableCard(object? item) => Vm.IsReorderMode &&
            (item is SshHostCardItem && Vm.IsFilterSsh || item is VncHostCardItem { Sortable: true } && Vm.IsFilterVnc);
        private long _lastCardScroll;

        private void DeviceCard_OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Border { DataContext: object item } card ||
                Visuals.VisualUpwardSearch<ButtonBase>(e.OriginalSource as DependencyObject) != null) return;
            if (!Vm.IsReorderMode)
            {
                if (e.ClickCount == 2)
                {
                    e.Handled = true;
                    Vm.CardCommands.Open.Execute(item);
                }
                return;
            }

            if (!SortableCard(item)) return;
            _cardPressPoint = e.GetPosition(this);
            e.Handled = card.CaptureMouse();
        }

        private void DeviceCard_OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is Border { IsMouseCaptured: true } card) card.ReleaseMouseCapture();
        }

        private void DeviceCard_OnMouseMove(object sender, MouseEventArgs e)
        {
            if (sender is not Border { IsMouseCaptured: true, DataContext: object item } card) return;
            if (e.LeftButton != MouseButtonState.Pressed || !SortableCard(item))
            {
                card.ReleaseMouseCapture();
                return;
            }
            var delta = e.GetPosition(this) - _cardPressPoint;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            card.ReleaseMouseCapture();
            _draggingCard = item;
            try
            {
                // The profile stays in this window. Only a format marker crosses the OLE drag boundary.
                DragDrop.DoDragDrop(card, new DataObject("RdpSync.DeviceCard", "move"), DragDropEffects.Move);
            }
            finally { _draggingCard = null; }
        }

        private void DeviceScroll_OnPreviewDragOver(object sender, DragEventArgs e)
        {
            if (!SortableCard(_draggingCard) || sender is not ScrollViewer scroll)
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }
            var y = e.GetPosition(scroll).Y;
            long now = Environment.TickCount64;
            if (now - _lastCardScroll < 40) return;
            if (y < 28) scroll.LineUp();
            else if (y > scroll.ActualHeight - 28) scroll.LineDown();
            else return;
            _lastCardScroll = now;
        }

        private void DeviceCard_OnDrop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            if (!SortableCard(_draggingCard) || sender is not Border { DataContext: object target } card ||
                target == _draggingCard || !SortableCard(target)) return;
            bool after = e.GetPosition(card).X > card.ActualWidth / 2;
            if (_draggingCard is SshHostCardItem ssh && target is SshHostCardItem sshTarget)
                Vm.DropSshHost(ssh, sshTarget, after);
            if (_draggingCard is VncHostCardItem vnc && target is VncHostCardItem vncTarget)
                Vm.DropVncHost(vnc, vncTarget, after);
            e.Effects = DragDropEffects.Move;
        }

        private Ssh.SshProfilesWindow? _sshProfiles;

        private void OpenSshProfiles(object sender, RoutedEventArgs e)
        {
            if (_sshProfiles == null)
            {
                _sshProfiles = new Ssh.SshProfilesWindow(() => _configurationService.WebDav) { Owner = this };
                _sshProfiles.Closed += (_, _) => { _sshProfiles = null; Vm.RefreshSshHosts(); };
                _sshProfiles.Show();
            }
            else
            {
                if (_sshProfiles.WindowState == WindowState.Minimized) _sshProfiles.WindowState = WindowState.Normal;
                _sshProfiles.Activate();
            }
        }

        private void WebDavPasswordBox_OnPasswordChanged(object sender, RoutedEventArgs e)
        {
            if (sender is PasswordBox pb && DataContext is MainWindowViewModel vm)
            {
                if (vm.WebDavEditPassword != pb.Password)
                {
                    vm.WebDavEditPassword = pb.Password;
                }
            }
        }

        private void OnWebDavPasswordChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (WebDavPasswordBox.Password != Vm.WebDavEditPassword)
                WebDavPasswordBox.Password = Vm.WebDavEditPassword;
        }

        private void SshPasswordBox_OnPasswordChanged(object sender, RoutedEventArgs e)
        {
            if (sender is PasswordBox pb && DataContext is MainWindowViewModel vm && vm.SshEditPassword != pb.Password)
                vm.SshEditPassword = pb.Password;
        }

        private void OnSshPasswordChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (SshPasswordBox.Password != Vm.SshEditPassword)
                SshPasswordBox.Password = Vm.SshEditPassword;
        }

        private void SshKeyPassphraseBox_OnPasswordChanged(object sender, RoutedEventArgs e)
        {
            if (sender is PasswordBox pb && DataContext is MainWindowViewModel vm && vm.SshEditKeyPassphrase != pb.Password)
                vm.SshEditKeyPassphrase = pb.Password;
        }

        private void OnSshKeyPassphraseChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (SshKeyPassphraseBox.Password != Vm.SshEditKeyPassphrase)
                SshKeyPassphraseBox.Password = Vm.SshEditKeyPassphrase;
        }

        public void ResetLocation()
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var screenEx = DisplayArea.GetCurrentScreenBySystemPosition(DisplayArea.GetMouseSystemPosition());
            this.WindowState = WindowState.Normal;
            if (this.Width > screenEx.VirtualWorkingArea.Width)
                this.Width = System.Math.Min(screenEx.VirtualWorkingArea.Width * 0.85, this.Width);
            if (this.Height > screenEx.VirtualWorkingArea.Height)
                this.Height = System.Math.Min(screenEx.VirtualWorkingArea.Height * 0.85, this.Height);
            this.Top = screenEx.VirtualWorkingAreaCenter.Y - this.Height / 2;
            this.Left = screenEx.VirtualWorkingAreaCenter.X - this.Width / 2;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (this.ShowInTaskbar)
            {
#if !DEBUG
                if (IoC.Get<ConfigurationService>().General.CloseButtonBehavior == (int)GeneralConfig.EnumCloseButtonBehavior.Exit)
                {
                    Vm.HideMe();
                    App.Close();
                    return;
                }
#endif
                Vm.HideMe();
                e.Cancel = true;
            }
            else
            {
                base.OnClosing(e);
            }
        }

        private void CommandFocusFilter_OnExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            if (Vm.IsWebDavDialogOpen) return;
            if (Vm.IsShownList && Vm.ActiveServerViewModel != null)
            {
                if (Vm.ActiveServerViewModel.TagListViewModel == null)
                    Vm.MainFilterIsFocused = true;
                else
                    Vm.ActiveServerViewModel.TagsPanelViewModel.FilterIsFocused = true;
            }
        }

        private void MainWindow_OnKeyDown(object sender, KeyEventArgs e)
        {
            if (this.DataContext is not MainWindowViewModel vm) return;

            if (vm.IsWebDavDialogOpen)
            {
                if (e.Key == Key.Escape)
                {
                    vm.IsWebDavDialogOpen = false;
                    e.Handled = true;
                }
                return;
            }

            if (Keyboard.FocusedElement is TextBox or PasswordBox)
            {
                return;
            }

            if (e.Key == Key.Escape)
            {
                if (vm.IsReorderMode)
                {
                    vm.CmdToggleReorderMode.Execute();
                    e.Handled = true;
                }
                else if (!vm.IsShownList)
                {
                    vm.ShowList(false);
                    e.Handled = true;
                }
            }
            else if (e.Key != Key.LeftCtrl && e.Key != Key.RightCtrl && e.Key != Key.LeftAlt && e.Key != Key.RightAlt && vm.IsShownList && Vm.ActiveServerViewModel != null)
            {
                if (Vm.ActiveServerViewModel.TagListViewModel == null)
                    Vm.MainFilterIsFocused = true;
                else
                    Vm.ActiveServerViewModel.TagsPanelViewModel.FilterIsFocused = true;
            }
        }

        private void ProcessingRing_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount >= 2)
                return;
            WinTitleBar_OnPreviewMouseDown(sender, e);
        }

        private void MainFilter_OnKeyUp(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || sender is not TextBox) return;
            var s = TagAndKeywordEncodeHelper.DecodeKeyword(Vm.MainFilterString);
            Vm.SetMainFilterString(s.KeyWords.Count == 0 ? null : s.TagFilterList, null);
        }

        public override void WinTitleBar_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (Vm.TopLevelViewModel != null)
                return;
            base.WinTitleBar_OnPreviewMouseDown(sender, e);
        }
    }
}

using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Timers;
using Dragablz;
using _1RM.Service;
using _1RM.Utils;
using _1RM.Utils.WindowsApi;
using _1RM.View.Host.ProtocolHosts;
using _1RM.View.Settings;
using _1RM.View.Utils;
using Stylet;

namespace _1RM.View.Host
{
    public class TabWindowViewModel : MaskLayerContainerScreenBase, IDisposable
    {
        public readonly string Token;
        public new TabWindowView View { get; private set; }
        public SettingsPageViewModel SettingsPage => IoC.Get<SettingsPageViewModel>();

        private IntPtr _hWndTabContent = IntPtr.Zero;
        private readonly Timer _timer_ObserveTabSwitching = new Timer(5);
        private ElapsedEventHandler _awaitTabSwitchingHandler = null!;
        private int _timer_Count = 0;
        private int _disposed = 0;
        private volatile string[] _connectionIdsSnapshot = Array.Empty<string>();

        public string[] GetConnectionIdsSnapshot() => _connectionIdsSnapshot;

        private void RefreshConnectionIdsSnapshot()
        {
            _connectionIdsSnapshot = Items
                .Where(x => x?.Content != null)
                .Select(x => x.Content.ConnectionId)
                .ToArray();
        }

        private void InitTabSwitchingTimer()
        {
            _timer_ObserveTabSwitching.AutoReset = false;
            _awaitTabSwitchingHandler = (sender, args) => AwaitTabSwitching();
            _timer_ObserveTabSwitching.Elapsed += _awaitTabSwitchingHandler;
        }

        public TabWindowViewModel(TabWindowView windowView)
        {
            View = windowView;
            Token = DateTime.Now.Ticks.ToString();
            Items.CollectionChanged += ItemsOnCollectionChanged;
            InitTabSwitchingTimer();
        }

        private void ItemsOnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            RefreshConnectionIdsSnapshot();
            RaisePropertyChanged(nameof(BtnCloseAllVisibility));
            View.UpdateHeaderLayout();
            if (Items.Count == 0 && System.Threading.Volatile.Read(ref _disposed) == 0 && !View.IsClosed)
            {
                View.Hide();
            }
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _timer_ObserveTabSwitching.Elapsed -= _awaitTabSwitchingHandler;
            try { _timer_ObserveTabSwitching.Stop(); } catch (ObjectDisposedException) { }
            try { _timer_ObserveTabSwitching.Dispose(); } catch (ObjectDisposedException) { }
            _connectionIdsSnapshot = Array.Empty<string>();
            Execute.OnUIThread(() =>
            {
                SelectedItem = null;
                Items.CollectionChanged -= ItemsOnCollectionChanged;
                foreach (var item in Items.ToArray())
                {
                    // Dispose TabItemViewModel event subscriptions; host disposal is owned by SessionControlService
                    // (and idempotent if already invoked).
                    if (item is IDisposable itemDisposable)
                    {
                        try { itemDisposable.Dispose(); } catch { }
                    }
                }
                Items.Clear();
            });
        }

        private string _title = "";
        public string Title
        {
            get => _title;
            set => SetAndNotifyIfChanged(ref _title, value);
        }

        public ResizeMode WindowResizeMode
        {
            get
            {
                if (SelectedItem?.Content == null
                    || SelectedItem.Content.CanResizeNow() == false)
                    return ResizeMode.NoResize;
                return ResizeMode.CanResize;
            }
        }

        public ObservableCollection<TabItemViewModel> Items { get; } = new ObservableCollection<TabItemViewModel>();

        public Visibility BtnCloseAllVisibility => Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        private TabItemViewModel? _selectedItem = null;
        public TabItemViewModel? SelectedItem
        {
            get => _selectedItem;
            set
            {
                if (System.Threading.Volatile.Read(ref _disposed) == 0)
                {
                    try { _timer_ObserveTabSwitching.Stop(); } catch (ObjectDisposedException) { }
                }

                // Get effective window of the current tab content.
                _hWndTabContent = GetCurrentTabContentWindow();

                if (_selectedItem != null)
                {
                    _selectedItem.Content.OnCanResizeNowChanged -= OnCanResizeNowChanged;
                }

                var old = _selectedItem;
                if (SetAndNotifyIfChanged(ref _selectedItem, value))
                {
                    if (old != null)
                        old.PropertyChanged -= SelectedItemOnPropertyChanged;
                    if (_selectedItem != null)
                        _selectedItem.PropertyChanged += SelectedItemOnPropertyChanged;
                    if (_selectedItem != null)
                    {
                        View.UpdateHeaderLayout();
                        View.RestoreDeviceSize(_selectedItem.Content.ProtocolServer);
                        SetTitle();
                        _selectedItem.Content.OnCanResizeNowChanged += OnCanResizeNowChanged;

                        // Here, the SelectedItem property has merely been assigned a new value;
                        // the tab switching process is not yet complete. Therefore, it is still
                        // not possible to give focus to the tab that will become active.

                        // Commented out for the reasons above.
                        // _selectedItem.Content.FocusOnMe();

                        // Since there is no event notification when a new tab becomes active,
                        // we use a timer to detect this change and then give focus to the newly
                        // active tab.
                        if (System.Threading.Volatile.Read(ref _disposed) == 0)
                        {
                            _timer_Count = 40;  // 5ms interval, total 200ms
                            try { _timer_ObserveTabSwitching.Start(); } catch (ObjectDisposedException) { }
                        }
                    }
                    foreach (var item in Items)
                    {
                        if (item is TabItemViewModel { Content: IntegrateHost ih })
                        {
                            ih.ShowWindow(item == value);
                        }
                    }
                    RaisePropertyChanged(nameof(WindowResizeMode));
                }
            }
        }

        private IntPtr GetCurrentTabContentWindow()
        {
            IntPtr hWndParent = Win32Api.FindWindow(null, this.Title);
            if (hWndParent == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            IntPtr last = IntPtr.Zero;
            do
            {
                IntPtr hWnd = Win32Api.FindWindowEx(hWndParent, last, null, "");
                if (hWnd != IntPtr.Zero && Win32Api.IsWindowVisible(hWnd))
                {
                    return hWnd;
                }
                last = hWnd;
            } while (last != IntPtr.Zero);
            return IntPtr.Zero;
        }

        private void AwaitTabSwitching()
        {
            if (System.Threading.Volatile.Read(ref _disposed) != 0 || _timer_Count <= 0 || App.ExitingFlag) return;
            _timer_Count--;
            try
            {
                Execute.OnUIThreadSync(() =>
                {
                    if (System.Threading.Volatile.Read(ref _disposed) != 0 || View.IsClosed || App.ExitingFlag) return;
                    var hWnd = GetCurrentTabContentWindow();
                    if (hWnd == IntPtr.Zero || hWnd == _hWndTabContent)
                    {
                        if (System.Threading.Volatile.Read(ref _disposed) == 0)
                        {
                            try { _timer_ObserveTabSwitching.Start(); } catch (ObjectDisposedException) { }
                        }
                    }
                    else
                    {
                        Win32Api.SetForegroundWindow(hWnd);
                    }
                });
            }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
        }

        private void SelectedItemOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TabItemViewModel.DisplayName))
            {
                SetTitle();
            }
        }

        private void OnCanResizeNowChanged()
        {
            RaisePropertyChanged(nameof(WindowResizeMode));
        }


        #region drag drop tab

        public IInterTabClient InterTabClient { get; } = new InterTabClient();

        #endregion drag drop tab

        private void SetTitle()
        {
            if (SelectedItem != null)
            {
                this.Title = SelectedItem.DisplayName + " - " + Assert.APP_DISPLAY_NAME;
            }
        }

        public bool TryRemoveItem(string connectionId)
        {
            var removed = false;
            Execute.OnUIThreadSync(() =>
            {
                var item = Items.FirstOrDefault(x => x.Content.ConnectionId == connectionId);
                if (item != null)
                {
                    Items.Remove(item);
                    // Dispose the item to release event subscriptions
                    if (item is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                    SelectedItem = Items.FirstOrDefault();
                    removed = true;
                }
            });
            return removed;
        }

        public void AddItem(TabItemViewModel newItem, string? afterConnectionId = null)
        {
            if (Items.Any(x => x.Content?.ConnectionId == newItem.Content.ConnectionId))
            {
                SelectedItem = Items.First(x => x.Content.ConnectionId == newItem.Content.ConnectionId);
                return;
            }
            var anchor = afterConnectionId == null ? null : GetItem(afterConnectionId);
            if (anchor == null) Items.Add(newItem);
            else Items.Insert(Items.IndexOf(anchor) + 1, newItem);
            newItem.Content.SetParentWindow(View);
            SelectedItem = newItem;
        }

        public TabItemViewModel? GetItem(string connectionId)
        {
            return Items.FirstOrDefault(x => x.Content.ConnectionId == connectionId);
        }


        #region CMD

        private RelayCommand? _cmdHostGoFullScreen;
        public RelayCommand CmdHostGoFullScreen
        {
            get
            {
                return _cmdHostGoFullScreen ??= new RelayCommand((o) =>
                {
                    if (this.SelectedItem?.Content?.CanResizeNow() ?? false)
                        IoC.Get<SessionControlService>().MoveSessionToFullScreen(SelectedItem.Content.ConnectionId);
                }, o => this.SelectedItem != null && (this.SelectedItem.Content?.CanFullScreen ?? false));
            }
        }

        private RelayCommand? _cmdOpenTabList;
        public RelayCommand CmdOpenTabList => _cmdOpenTabList ??= new RelayCommand(o => View.OpenTabList(o));

        private RelayCommand? _cmdInvokeLauncher;
        public RelayCommand CmdInvokeLauncher
        {
            get
            {
                return _cmdInvokeLauncher ??= new RelayCommand((o) => { IoC.Get<LauncherWindowViewModel>().ShowMe(); }, o => this.SelectedItem != null);
            }
        }

        private RelayCommand? _cmdShowTabByIndex;
        public RelayCommand CmdShowTabByIndex
        {
            get
            {
                return _cmdShowTabByIndex ??= new RelayCommand((o) =>
                {
                    if (int.TryParse(o?.ToString() ?? "0", out int i))
                    {
                        if (i > 0 && i <= Items.Count)
                        {
                            SelectedItem = Items[i - 1];
                        }
                    }
                }, o => this.SelectedItem != null);
            }
        }

        private RelayCommand? _cmdGoMinimize;
        public RelayCommand CmdGoMinimize
        {
            get
            {
                return _cmdGoMinimize ??= new RelayCommand((_) =>
                {
                    if (this.View is Window window)
                    {
                        window.WindowState = WindowState.Minimized;
                    }
                });
            }
        }

        private RelayCommand? _cmdGoMaximize;
        public RelayCommand CmdGoMaximize
        {
            get
            {
                return _cmdGoMaximize ??= new RelayCommand((o) =>
                {
                    if (View.WindowStyle == WindowStyle.None)
                    {
                        View.ToggleCaptionFullscreen();
                        return;
                    }
                    if (View.WindowState != WindowState.Maximized)
                    {
                        View.WindowState = WindowState.Maximized;
                    }
                    else
                    {
                        View.WindowStyle = WindowStyle.SingleBorderWindow;
                        View.WindowState = WindowState.Normal;
                    }
                });
            }
        }


        private RelayCommand? _cmdGoMaximizeF11;
        public RelayCommand CmdGoMaximizeF11
        {
            get
            {
                return _cmdGoMaximizeF11 ??= new RelayCommand(_ => View.ToggleCaptionFullscreen());
            }
        }

        private readonly object _canCmdClose = new object();
        private RelayCommand? _cmdCloseAll;
        public RelayCommand CmdCloseAll
        {
            get
            {
                return _cmdCloseAll ??= new RelayCommand((o) =>
                {
                    if (this.Items.Count <= 0 || App.ExitingFlag != false) return;
                    lock (_canCmdClose)
                    {
                        if (this.Items.Count <= 0 || App.ExitingFlag != false) return;
                        if (IoC.Get<ConfigurationService>().General.ConfirmBeforeClosingSession == true
                            && false == MessageBoxHelper.Confirm(IoC.Translate("Are you sure you want to close the connection?"), ownerViewModel: this))
                        {
                        }
                        else
                        {
                            IoC.Get<SessionControlService>().CloseProtocolHostAsync(
                                Items
                                    .Select(x => x.Content.ConnectionId).ToArray());
                        }
                    }
                });
            }
        }

        private RelayCommand? _cmdClose;
        public RelayCommand CmdClose
        {
            get
            {
                return _cmdClose ??= new RelayCommand((o) =>
                {
                    lock (_canCmdClose)
                    {
                        if (IoC.Get<ConfigurationService>().General.ConfirmBeforeClosingSession == true
                            && App.ExitingFlag == false
                            && false == MessageBoxHelper.Confirm(IoC.Translate("Are you sure you want to close the connection?"), ownerViewModel: this))
                        {
                        }
                        else
                        {
                            HostBase? host = null;
                            if (o is string connectionId)
                            {
                                host = Items.FirstOrDefault(x => x.Content.ConnectionId == connectionId)?.Content;
                            }
                            else
                            {
                                host = SelectedItem?.Content;
                            }

                            if (host != null)
                            {
                                IoC.Get<SessionControlService>().CloseProtocolHostAsync(host.ConnectionId);
                            }
                        }
                    }
                }, o => this.SelectedItem != null);
            }
        }

        #endregion CMD
    }

    public class InterTabClient : IInterTabClient
    {
        /// <summary>
        /// split tab window
        /// </summary>
        /// <param name="interTabClient"></param>
        /// <param name="partition"></param>
        /// <param name="source"></param>
        /// <returns></returns>
        public INewTabHost<Window> GetNewHost(IInterTabClient interTabClient, object partition, TabablzControl source)
        {
            var v = new TabWindowView();
            IoC.Get<SessionControlService>().AddTab(v);
            return new NewTabHost<Window>(v, v.TabablzControl);
        }

        /// <summary>
        /// merge tab window
        /// </summary>
        /// <param name="tabControl"></param>
        /// <param name="window"></param>
        /// <returns></returns>
        public TabEmptiedResponse TabEmptiedHandler(TabablzControl tabControl, Window window)
        {
            if (window is TabWindowView tab)
            {
                tab.GetViewModel().Items.Clear();
                IoC.Get<SessionControlService>().CleanupProtocolsAndWindows();
            }
            return TabEmptiedResponse.CloseWindowOrLayoutBranch;
        }
    }
}

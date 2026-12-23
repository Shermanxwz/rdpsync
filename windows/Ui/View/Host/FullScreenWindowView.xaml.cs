using RdpSync.Platform;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using _1RM.Model;
using _1RM.Model.Protocol;
using _1RM.Service;
using _1RM.Service.Locality;
using _1RM.Utils;
using _1RM.View.Host.ProtocolHosts;
using Stylet;

namespace _1RM.View.Host
{
    public partial class FullScreenWindowView : AppWindow
    {
        private HostBase? _host = null;
        private FullscreenFloatingOrbWindow? _orb = null;

        public HostBase? Host
        {
            get => _host;
            private set
            {
                if (Equals(_host, value) == false)
                {
                    _host = value;
                    SetContent();
                }
            }
        }

        public static FullScreenWindowView Create(string token, HostBase host, TabWindowView? fromTab)
        {
            FullScreenWindowView? view = null;
            Execute.OnUIThreadSync(() =>
            {
                view = new FullScreenWindowView();
                view.LastTabToken = token;

                // full screen placement
                DisplayArea? screenEx;
                if (fromTab != null)
                    screenEx = DisplayArea.GetCurrentScreen(fromTab);
                else if (host.ProtocolServer is RDP rdp
                         && rdp.RdpFullScreenFlag == ERdpFullScreenFlag.EnableFullScreen
                         && LocalityConnectRecorder.RdpCacheGet(rdp.Id) is { } setting
                         && setting.FullScreenLastSessionScreenIndex >= 0
                         && setting.FullScreenLastSessionScreenIndex < System.Windows.Forms.Screen.AllScreens.Length)
                    screenEx = DisplayArea.GetCurrentScreen(setting.FullScreenLastSessionScreenIndex);
                else
                    screenEx = DisplayArea.GetCurrentScreen(IoC.Get<MainWindowView>());
                if (screenEx != null)
                {
                    view.Top = screenEx.VirtualWorkingAreaCenter.Y - view.Height / 2;
                    view.Left = screenEx.VirtualWorkingAreaCenter.X - view.Width / 2;
                }
            });
            return view!;
        }

        public const int DESIGN_WIDTH = 600;
        public const int DESIGN_HEIGHT = 480;
        private FullScreenWindowView()
        {
            InitializeComponent();

            WindowStartupLocation = WindowStartupLocation.Manual;

            Loaded += OnWindowLoaded;
            Closed += OnWindowClosed;
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            this.Width = DESIGN_WIDTH;
            this.Height = DESIGN_HEIGHT;
            SetContent();
            // Unsubscribe from Loaded event after it fires once to prevent memory leak
            Loaded -= OnWindowLoaded;
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            DetachOrb();
            if (Host != null)
            {
                IoC.Get<SessionControlService>().CloseProtocolHostAsync(Host.ConnectionId);
            }
        }

        private void DetachOrb()
        {
            if (_orb != null)
            {
                _orb.DetachAndClose();
                _orb = null;
            }
        }

        private void ApplyGenericBorderlessFullscreen()
        {
            var handle = new WindowInteropHelper(this).Handle;
            var screen = handle != IntPtr.Zero
                ? System.Windows.Forms.Screen.FromHandle(handle)
                : (System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0]);
            var screenEx = new DisplayArea(screen);
            var scale = screenEx.ScaleFactor > 0 ? screenEx.ScaleFactor : 1.0;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Left = screen.Bounds.Left / scale;
            Top = screen.Bounds.Top / scale;
            Width = Math.Ceiling(screen.Bounds.Width / scale);
            Height = Math.Ceiling(screen.Bounds.Height / scale);
        }

        private void AttachOrbForHost(HostBase host)
        {
            DetachOrb();
            Action onExit = host is AxMsRdpClient09Host rdpHost
                ? () => rdpHost.ExitFullScreenToWindow()
                : () => IoC.Get<SessionControlService>().MoveSessionToTabWindow(host.ConnectionId);
            Action? onCtrlAltDel = host is AxMsRdpClient09Host rdpHost2
                ? () => rdpHost2.SendCtrlAltDel()
                : null;
            IReadOnlyList<(string Label, Action Action)>? extraActions = host is ScrcpyTabHost scrcpyHost
                ? new (string, Action)[]
                {
                    ("电源 / 息屏", () => scrcpyHost.ToggleDisplayPower()),
                    ("无损 PNG 截图", () => scrcpyHost.CaptureLosslessScreenshot()),
                    ("远程文件管理", () => scrcpyHost.OpenFileExplorer()),
                }
                : null;
            if (host is VncTabHost vnc)
                extraActions = vnc.Shortcuts();
            _orb = new FullscreenFloatingOrbWindow(
                this,
                onExitFullscreen: onExit,
                onReconnect: () => host.ReConn(),
                onSendCtrlAltDel: onCtrlAltDel,
                onDisconnectAndClose: () => IoC.Get<SessionControlService>().CloseProtocolHostAsync(host.ConnectionId),
                extraActions: extraActions);
            _orb.AttachAndShow();
        }

        private void SetContent()
        {
            Execute.OnUIThread(() =>
            {
                // !set content first
                if (this.IsLoaded && Equals(this.Content, Host) == false)
                {
                    this.Content = Host;
                }
                // !then set host
                if (this.IsLoaded && Host != null)
                {
                    this.Title = Host.ProtocolServer.DisplayName + " - " + Host.ProtocolServer.SubTitle;
                    this.Icon = IoC.Get<ConfigurationService>().General.ShowSessionIconInSessionWindow ?
                        Host.ProtocolServer.IconImg : null;
                    if (Host is not AxMsRdpClient09Host)
                    {
                        ApplyGenericBorderlessFullscreen();
                    }
                    Host.SetParentWindow(this);
                    AttachOrbForHost(Host);
                }
                else if (Host == null)
                {
                    DetachOrb();
                }
            });
        }

        public void ShowOrHide(HostBase? host)
        {
            Execute.OnUIThreadSync(() =>
            {
                Host = null;
                Host = host;
                if (host == null)
                {
                    DetachOrb();
                    this.Hide();
                }
                else
                {
                    this.Show();
                    if (this.IsLoaded && _orb == null)
                        AttachOrbForHost(host);
                }
            });
        }

        public string LastTabToken { get; set; } = "";
    }
}

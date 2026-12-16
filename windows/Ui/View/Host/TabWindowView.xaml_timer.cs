using System.Runtime.InteropServices;
using System.Timers;
using System;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using _1RM.Model.Protocol;
using _1RM.Service;
using _1RM.View.Host.ProtocolHosts;
using Stylet;
using ProtocolHostType = _1RM.View.Host.ProtocolHosts.ProtocolHostType;
using Timer = System.Timers.Timer;

namespace _1RM.View.Host
{
    public partial class TabWindowView
    {
        private readonly Timer _timer4CheckForegroundWindow = new Timer();
        private int _timerDisposed = 0;

        private void TimerInitOnLoaded()
        {
            if (System.Threading.Volatile.Read(ref _timerDisposed) != 0) return;
            _timer4CheckForegroundWindow.Interval = 100;
            _timer4CheckForegroundWindow.AutoReset = false;
            _timer4CheckForegroundWindow.Elapsed -= Timer4CheckForegroundWindowOnElapsed;
            _timer4CheckForegroundWindow.Elapsed += Timer4CheckForegroundWindowOnElapsed;
            _timer4CheckForegroundWindow.Start();
        }

        private void TimerDispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _timerDisposed, 1) != 0) return;
            try
            {
                _timer4CheckForegroundWindow.Elapsed -= Timer4CheckForegroundWindowOnElapsed;
                _timer4CheckForegroundWindow.Stop();
                _timer4CheckForegroundWindow.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private IntPtr _lastActivatedWindowHandle = IntPtr.Zero;

        private void Timer4CheckForegroundWindowOnElapsed(object? sender, ElapsedEventArgs e)
        {
            if (System.Threading.Volatile.Read(ref _timerDisposed) != 0 || App.ExitingFlag) return;
            try { _timer4CheckForegroundWindow.Stop(); } catch (ObjectDisposedException) { return; }
            try
            {
                RunForRdpV2();
                RunForIntegrate();
            }
            catch (Exception ex)
            {
                LocalDiagnostics.Record(LocalDiagnostics.Level.Warning, ex);
            }
            finally
            {
                if (System.Threading.Volatile.Read(ref _timerDisposed) == 0 && !App.ExitingFlag)
                {
                    try { _timer4CheckForegroundWindow.Start(); } catch (ObjectDisposedException) { }
                }
            }
        }


        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>
        /// 0. Record the current ActivatedWindowHandle every time
        /// 1. If the current ActivatedWindowHandle is the integrated exe, move the Tab to the foreground one time (BringWindowToTop(_myHandle);, achieving that after clicking the integrated exe, the tab is brought to the front and not obscured by other programs.
        /// 2. If isTimer is False and the current focus is on the Tab, then set the focus on the integrated exe. (To ensure that the focus is not lost after clicking on the tab label)
        /// </summary>
        private void RunForIntegrate()
        {
            bool isIntegrate = Vm?.SelectedItem?.Content?.GetProtocolHostType() == ProtocolHostType.Integrate;
            IntPtr hWnd = IntPtr.Zero;
            if (isIntegrate)
            {
                try
                {
                    hWnd = this.Vm.SelectedItem.Content.GetHostHwnd();
                }
                catch (Exception ex)
                {
                    LocalDiagnostics.Record(LocalDiagnostics.Level.Warning);
                }
            }

            var nowActivatedWindowHandle = GetForegroundWindow();
            if (hWnd != IntPtr.Zero)
            {
                // bring Tab window to top, when the host content is Integrate.
                if (nowActivatedWindowHandle == hWnd && _lastActivatedWindowHandle != hWnd)
                {
                    LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                    BringWindowToTop(_myHandle);
                }
            }

            // focus content when tab is focused when the focus is back to tab window
            if (nowActivatedWindowHandle == _myHandle && _lastActivatedWindowHandle != _myHandle
                                                      && !(isIntegrate && System.Windows.Forms.Control.MouseButtons == MouseButtons.Left))
            {
                LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                Vm?.SelectedItem?.Content?.FocusOnMe();
            }
            _lastActivatedWindowHandle = nowActivatedWindowHandle;
        }

        /****
         * THE PURPOSE OF THIS FUNCTION IS TO:
         * - LET YOUR LOCAL DESKTOP WINDOW GET FOCUS WHEN YOU MOVE THE CURSOR OUT OF THE RDP WINDOW
         * - LET THE RDP WINDOW GET FOCUS WHEN YOU MOVE THE CURSOR INTO THE RDP WINDOW
         * - CAUTION: PAY ATTENTION TO THE RESIZE OF THE RDP WINDOW, IT MAY CAUSE THE CURSOR TO MOVE OUT OF THE RDP WINDOW, SO WE NEED TO CHECK IF THE LEFT MOUSE BUTTON IS PRESSED OR NOT
         ***/

        #region RunForRdp

        [StructLayout(LayoutKind.Sequential)]
        internal struct Win32Point
        {
            public Int32 X;
            public Int32 Y;
        };

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetCursorPos(ref Win32Point pt);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Win32Point point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

        private const uint GaRoot = 2;

        private static Point GetMousePosition()
        {
            var w32Mouse = new Win32Point();
            GetCursorPos(ref w32Mouse);
            return new Point(w32Mouse.X, w32Mouse.Y);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        private static bool IsMouseInside(Window window)
        {
            var w32Mouse = new Win32Point();
            GetCursorPos(ref w32Mouse);
            Point mousePos = new Point(w32Mouse.X, w32Mouse.Y);
            Point windowPos = new Point(-1, -1);
            Point windowBottomRight = new Point(-1, -1);
            IntPtr myHandle = IntPtr.Zero;
            if (App.ExitingFlag) return false;
            try
            {
                Execute.OnUIThreadSync(() =>
                {
                    if (!window.IsLoaded || window.WindowState == WindowState.Minimized) return; // avoid PointToScreen throwing exception when window is not loaded or minimized
                    if (window is AppWindow { IsClosed: true }) return;
                    windowPos = window.PointToScreen(new Point(0, 0));
                    windowBottomRight = window.PointToScreen(new Point(window.Width, window.Height));
                    var helper = new System.Windows.Interop.WindowInteropHelper(window);
                    myHandle = helper.Handle;
                });
            }
            catch
            {
                return false;
            }

            if (myHandle == IntPtr.Zero)
                return false;

            bool inRect = mousePos.X >= windowPos.X && mousePos.X <= windowBottomRight.X && mousePos.Y >= windowPos.Y && mousePos.Y <= windowBottomRight.Y;
            if (!inRect)
                return false;

            var hitWindow = WindowFromPoint(w32Mouse);
            if (hitWindow == IntPtr.Zero)
                return false;

            var hitRoot = GetAncestor(hitWindow, GaRoot);
            if (hitRoot != IntPtr.Zero && hitRoot != myHandle)
                return false;

#if DEBUG
            var r = true;
#endif
            return true;
        }


        private int _rdpStage = 0; // flag: 0 - not connected, 1 - RDP got focus, 2 - RDP lost focus desk got focus(focus can rollback to RDP), 3 - RDP lost focus desk lost focus (focus can cannot rollback to RDP)

        private void RunForRdp()
        {
            if (Vm?.SelectedItem?.Content?.ProtocolServer.Protocol != RDP.ProtocolName)
                return;
            if (Vm?.SelectedItem?.Content?.Status != ProtocolHosts.ProtocolHostStatus.Connected)
                return;

            // Fix the resizing bug introduced by #648, see https://github.com/1Remote/1Remote/issues/797 for more details
            bool isMousePressed = System.Windows.Forms.Control.MouseButtons == MouseButtons.Left
                                  || System.Windows.Forms.Control.MouseButtons == MouseButtons.Right
                                  || System.Windows.Forms.Control.MouseButtons == MouseButtons.Middle;
            if (isMousePressed)
            {
#if DEBUG
                LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
#endif
                return;
            }

            var nowActivatedWindowHandle = GetForegroundWindow();
            var desktopHandle = GetDesktopWindow();

#if DEBUG
            LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
#endif

            bool isMouseInside = IsMouseInside(this);

            if (_rdpStage == 1 && !isMouseInside)
            {
                // 1 - RDP has focus AND mouse is not inside the tab window, then switch focus to desktop, user input will not be sent to RDP
                _rdpStage = 2;
                SetForegroundWindow(desktopHandle);
            }
            else if (_rdpStage == 2)
            {
                // if focus is on another window, then stage = 3
                if (nowActivatedWindowHandle != desktopHandle)
                {
                    _rdpStage = 3;
                }
                // mouse back to tab window, then focus back to RDP
                else if (isMouseInside)
                {
                    SetForegroundWindow(_myHandle);
                    _rdpStage = 1;
                }
            }
            else if (_rdpStage == 3)
            {
                // 3 - neither RDP nor local desktop has focus, cannot rollback to RDP, do nothing
            }

            if (_rdpStage != 1 && isMouseInside && _myHandle == nowActivatedWindowHandle)
            {
                _rdpStage = 1;
            }
        }


        private void RunForRdpV2()
        {
            if (Vm?.SelectedItem?.Content?.ProtocolServer.Protocol != RDP.ProtocolName)
                return;
            //if (Vm?.SelectedItem?.Content is not IntegrateHostForWinFrom ihfw)
            //    return;
            if (Vm?.SelectedItem?.Content?.Status != ProtocolHosts.ProtocolHostStatus.Connected)
                return;

            if (IoC.Get<ConfigurationService>().General.TabWindowSetFocusToLocalDesktopOnMouseLeaveRdpWindow)
            {


                bool isMousePressed = System.Windows.Forms.Control.MouseButtons == MouseButtons.Left
                                      || System.Windows.Forms.Control.MouseButtons == MouseButtons.Right
                                      || System.Windows.Forms.Control.MouseButtons == MouseButtons.Middle;
                var nowActivatedWindowHandle = GetForegroundWindow();
                IntPtr rdpHandle = IntPtr.Zero;
                if (Vm?.SelectedItem?.Content is AxMsRdpClient09Host rdpHost)
                {
                    rdpHandle = _myHandle;
                }
                else
                {
                    // rdpHandle = ihfw.GetHostHwnd();
                    // throw new NotImplementedException();
                    return;
                }

                if (IsMouseInside(this))
                {
                    if (nowActivatedWindowHandle != rdpHandle)
                    {
                        LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                        SetForegroundWindow(rdpHandle);
                    }
                }
                else if (nowActivatedWindowHandle == rdpHandle)
                {
                    // !isMousePressed is to fix the resizing bug introduced by #648
                    // Stay focused while the mouse is pressed to avoid losing focus when resizing the RDP window,
                    // see https://github.com/1Remote/1Remote/issues/797 for more details
                    if (!isMousePressed)
                    {
                        // RDP has focus AND mouse is not inside the tab window, then switch focus to desktop, user input will not be sent to RDP.
                        LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                        SetForegroundWindow(GetDesktopWindow());
                    }
                }
            }

            #endregion
        }
    }
}

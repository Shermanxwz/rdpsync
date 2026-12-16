using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using _1RM.View.Host;
using _1RM.View.Host.ProtocolHosts;
using Stylet;

namespace _1RM.Service
{
    public partial class SessionControlService
    {
        public void AddTab(TabWindowView tab)
        {
            lock (_dictLock)
            {
                var token = tab.Token;
                Debug.Assert(!_token2TabWindows.ContainsKey(token));
                Debug.Assert(!string.IsNullOrEmpty(token));
                _token2TabWindows.TryAdd(token, tab);
                tab.Activated += (sender, args) =>
                    _lastTabToken = tab.Token;
            }
        }

        private FullScreenWindowView MoveToExistedFullScreenWindow(HostBase host, TabWindowView? fromTab)
        {
            // restore from tab to full
            var full = _connectionId2FullScreenWindows[host.ConnectionId];
            full.LastTabToken = "";
            // full screen placement
            if (fromTab != null)
            {
                var screenEx = DisplayArea.GetCurrentScreen(fromTab);
                full.Top = screenEx.VirtualWorkingAreaCenter.Y - full.Height / 2;
                full.Left = screenEx.VirtualWorkingAreaCenter.X - full.Width / 2;
                full.LastTabToken = _lastTabToken;
            }
            full.ShowOrHide(host);
            return full;
        }

        private FullScreenWindowView MoveToNewFullScreenWindow(HostBase host, TabWindowView? fromTab)
        {
            // first time to full
            var full = FullScreenWindowView.Create(fromTab?.Token ?? "", host, fromTab);
            full.ShowOrHide(host);
            _connectionId2FullScreenWindows.TryAdd(host.ConnectionId, full);
            return full;
        }


        public void MoveSessionToFullScreen(string connectionId)
        {
            if (!_connectionId2Hosts.ContainsKey(connectionId))
                throw new NullReferenceException($"can not find host by connectionId = `{connectionId}`");

            var host = _connectionId2Hosts[connectionId];

            // remove from old parent
            var tab = GetTabByConnectionId(connectionId);
            if (tab != null)
            {
                // if tab is not loaded, do not allow move to full-screen, 防止 loaded 事件中的逻辑覆盖
                if (tab.IsLoaded == false)
                    return;

                tab.GetViewModel().TryRemoveItem(connectionId);
                LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
            }

            // move to full-screen-window
            var full = _connectionId2FullScreenWindows.ContainsKey(connectionId) ?
                this.MoveToExistedFullScreenWindow(host, tab) :
                this.MoveToNewFullScreenWindow(host, tab);

            this.CleanupProtocolsAndWindows();

            LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
            PrintCacheCount();
        }

        public void MoveSessionToTabWindow(string connectionId)
        {
            if (!_connectionId2Hosts.TryGetValue(connectionId, out var host))
                return;
            LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);

            // Always run window transitions on the UI thread without holding _dictLock across UI calls.
            Execute.OnUIThreadSync(() =>
            {
                TabWindowView tab;
                if (host.ParentWindow is FullScreenWindowView full)
                {
                    if (full.IsLoaded == false)
                    {
                        // if FullScreenWindowView is not loaded, do not allow move to tab, 防止 loaded 事件中的逻辑覆盖
                        return;
                    }

                    tab = this.GetOrCreateTabWindow(full.LastTabToken ?? "", host.ProtocolServer);
                    if (tab.IsClosed)
                    {
                        tab = this.GetOrCreateTabWindow("", host.ProtocolServer);
                    }

                    LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                    // !importance: do not close old FullScreenWindowView, or RDP will lose conn bar when restore from tab to fullscreen.
                    full.ShowOrHide(null);
                }
                else
                {
                    tab = this.GetOrCreateTabWindow("", host.ProtocolServer);
                }

                // assign host to tab
                if (tab.GetViewModel().Items.All(x => x.Content != host))
                {
                    // move
                    tab.GetViewModel().AddItem(new TabItemViewModel(host, host.ProtocolServer.DisplayName));
                }
                else
                {
                    // just show
                    tab.GetViewModel().SelectedItem = tab.GetViewModel().Items.First(x => x.Content == host);
                }
                tab.Activate();
                LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                PrintCacheCount();
            });
        }


        /// <summary>
        /// get a tab for server,
        /// if assignTabToken == null, create a new tab
        /// if assignTabToken != null, find _token2tabWindows[assignTabToken], if _token2tabWindows[assignTabToken] is null, then create a new tab
        /// </summary>
        /// <param name="assignTabToken"></param>
        /// <returns></returns>
        private TabWindowView GetOrCreateTabWindow(string assignTabToken, _1RM.Model.Protocol.Base.ProtocolBase device)
        {
            TabWindowView? ret = TryFindExistingTabWindow(assignTabToken);
            if (ret != null)
                return ret;

            // Create and show TabWindowView on the UI thread OUTSIDE _dictLock, and never Thread.Sleep on the UI thread.
            Execute.OnUIThreadSync(() =>
            {
                ret = TryFindExistingTabWindow(assignTabToken);
                if (ret != null) return;
                ret = new TabWindowView(device);
                AddTab(ret);
                ret.Show();
                ret.ShowInTaskbar = true;
                _lastTabToken = ret.Token;
            });
            Debug.Assert(ret != null);
            return ret!;
        }

        private TabWindowView? TryFindExistingTabWindow(string assignTabToken)
        {
            lock (_dictLock)
            {
                TabWindowView? candidate = null;
                if (_token2TabWindows.TryGetValue(assignTabToken, out var assigned))
                {
                    candidate = assigned;
                }
                else if (string.IsNullOrEmpty(assignTabToken))
                {
                    if (_token2TabWindows.TryGetValue(_lastTabToken, out var last))
                    {
                        candidate = last;
                    }
                    else if (_token2TabWindows.IsEmpty == false)
                    {
                        candidate = _token2TabWindows.Last().Value;
                    }
                }
                return candidate is { IsClosed: false, IsClosing: false } ? candidate : null;
            }
        }

        public TabWindowView? GetTabByConnectionId(string connectionId)
        {
            lock (_dictLock)
                return _token2TabWindows.Values.FirstOrDefault(x => x.GetViewModel().GetConnectionIdsSnapshot().Contains(connectionId));
        }
    }
}
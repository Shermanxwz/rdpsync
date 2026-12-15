using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using _1RM.Model;
using _1RM.Utils;
using _1RM.View;
using Stylet;
using Application = System.Windows.Application;

namespace _1RM.Service
{
    internal sealed record RecentSession(string Label, DateTime LastUsed, Action Open);

    public class TaskTrayService
    {

        ~TaskTrayService()
        {
            TaskTrayDispose();
        }

        #region TaskTray

        private System.Windows.Forms.NotifyIcon? _taskTrayIcon = null;
        public void TaskTrayInit()
        {
            Debug.Assert(Application.GetResourceStream(AppResources.GetUriFromCurrentAssembly("LOGO.ico"))?.Stream != null);
#if DEBUG
            var icon = new System.Drawing.Icon(Application.GetResourceStream(AppResources.GetUriFromCurrentAssembly("LOGO_D.ico")).Stream);
#else
            var icon = new System.Drawing.Icon(Application.GetResourceStream(AppResources.GetUriFromCurrentAssembly("LOGO.ico")).Stream);
#endif
            Debug.Assert(icon != null);
            Execute.OnUIThreadSync(() =>
            {
                _taskTrayIcon ??= new System.Windows.Forms.NotifyIcon
                {
                    Text = Assert.APP_DISPLAY_NAME,
                    BalloonTipText = "",
                    Icon = icon,
                    Visible = true
                };
                _taskTrayIcon.Visible = false;
                ReloadTaskTrayContextMenu();
                GlobalEventHelper.OnLanguageChanged -= ReloadTaskTrayContextMenu;
                GlobalEventHelper.OnLanguageChanged += ReloadTaskTrayContextMenu;
                _taskTrayIcon.MouseClick -= TaskTrayIconOnMouseDoubleClick;
                _taskTrayIcon.MouseClick += TaskTrayIconOnMouseDoubleClick;
                _taskTrayIcon.Visible = true;
            });
        }

        private void TaskTrayIconOnMouseDoubleClick(object? sender, MouseEventArgs e)
        {
            if (_taskTrayIcon?.Visible == true
                && e.Button == System.Windows.Forms.MouseButtons.Left)
            {
                IoC.Get<MainWindowViewModel>()?.ShowMe();
            }
        }

        public void TaskTrayDispose()
        {
            // Unsubscribe from static events to prevent memory leaks
            GlobalEventHelper.OnLanguageChanged -= ReloadTaskTrayContextMenu;

            if (_taskTrayIcon != null)
            {
                _taskTrayIcon.Visible = false;
                _taskTrayIcon.ContextMenuStrip?.Dispose();
                _taskTrayIcon.Dispose();
                _taskTrayIcon = null;
            }
        }


        public void ReloadTaskTrayContextMenu()
        {
            Execute.OnUIThreadSync(() =>
            {
                // rebuild TaskTrayContextMenu while language changed
                if (_taskTrayIcon == null) return;

                var oldMenu = _taskTrayIcon.ContextMenuStrip;
                _taskTrayIcon.ContextMenuStrip = BuildMenu(IoC.Get<ConfigurationService>().General.ShowRecentlySessionInTray);
                oldMenu?.Dispose();
            });
        }

        private static IEnumerable<RecentSession> RecentSessions()
        {
            var servers = IoC.Get<GlobalData>().VmItemList
                .Where(item => item.LastConnectTime > DateTime.MinValue)
                .Select(item => new RecentSession(item.Server.DisplayName, item.LastConnectTime,
                    () => GlobalEventHelper.OnRequestServerConnect?.Invoke(item.Server, fromView: "Tray")));
            return servers.Concat(IoC.Get<MainWindowViewModel>().RecentProfileSessions());
        }

        internal static void PopulateRecent(ContextMenuStrip menu, IEnumerable<RecentSession> sessions)
        {
            // Keep the toggle and Exit. Resolve names again each time so that
            // deletes, renames, search filters and WebDAV pulls cannot leave stale entries.
            while (menu.Items.Count > 2)
            {
                var oldItem = menu.Items[0];
                menu.Items.RemoveAt(0);
                oldItem.Dispose();
            }
            var index = 0;
            foreach (var recent in sessions.OrderByDescending(s => s.LastUsed).Take(20))
            {
                var text = recent.Label;
                if (text.Length > 30) text = text[..(char.IsHighSurrogate(text[29]) ? 29 : 30)] + "…";
                var entry = new ToolStripMenuItem(text.Replace("&", "&&"));
                entry.Click += (_, _) => recent.Open();
                menu.Items.Insert(index++, entry);
            }
            if (index > 0) menu.Items.Insert(index, new ToolStripSeparator());
        }

        internal ContextMenuStrip BuildMenu(bool showRecent)
        {
            var menu = new ContextMenuStrip();
            if (showRecent) menu.Opening += (_, _) => PopulateRecent(menu, RecentSessions());

            var toggle = new ToolStripMenuItem(IoC.Translate("Show recently used here")) { Checked = showRecent };
            toggle.Click += (_, _) =>
            {
                var config = IoC.Get<ConfigurationService>();
                config.General.ShowRecentlySessionInTray = !showRecent;
                config.Save();
                ReloadTaskTrayContextMenu();
            };
            menu.Items.Add(toggle);
            menu.Items.Add(new ToolStripMenuItem(IoC.Translate("Exit"), null, (_, _) =>
            {
                TaskTrayDispose();
                App.Close();
            }));
            return menu;
        }
        #endregion
    }
}

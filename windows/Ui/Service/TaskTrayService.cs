using System;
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

        internal ContextMenuStrip BuildMenu(bool showRecent)
        {
            var menu = new ContextMenuStrip();
            if (showRecent)
            {
                var recent = IoC.Get<GlobalData>().VmItemList
                    .Where(x => x.LastConnectTime > DateTime.MinValue)
                    .OrderByDescending(x => x.LastConnectTime).Take(20);
                foreach (var vm in recent)
                {
                    var text = $"{vm.Server.DisplayName}";
                    if (text.Length > 30) text = text[..30] + "…";
                    var session = new ToolStripMenuItem(text.Replace("&", "&&"));
                    session.Click += (_, _) => GlobalEventHelper.OnRequestServerConnect?.Invoke(vm.Server, fromView: "Tray");
                    menu.Items.Add(session);
                }
                if (menu.Items.Count > 0) menu.Items.Add(new ToolStripSeparator());
            }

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

// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using _1RM.Service;
using _1RM.Service.Vnc;
using static _1RM.View.Host.ProtocolHosts.SessionToolbar;

namespace _1RM.View.Host.ProtocolHosts;

public sealed partial class VncTabHost
{
    private ContextMenu? _displayMenu;
    private Button? _infoButton;
    private Button? _displayButton;

    private VncStats? EffectiveStats => _stats is { } stats && stats.Preset != _quality
        ? stats with { Preset = _quality, Tier = new VncQuality(_quality).Tier }
        : _stats;

    private void RefreshTelemetry()
    {
        var stats = EffectiveStats;
        if (_infoButton != null) _infoButton.ToolTip = stats?.ToString() ?? "连接信息";
        if (_displayButton != null)
            _displayButton.ToolTip = "画质与分辨率" + (stats == null ? "" : " · " + stats.Quality);
    }

    private void DisplayMenu(StackPanel items)
    {
        var menu = _displayMenu = new ContextMenu { Placement = PlacementMode.Left };
        _displayButton = MakeToolBtn("\uE7F4", "画质与分辨率", () => menu.IsOpen = true);
        _displayButton.Focusable = false;
        _displayButton.ContextMenu = menu;
        items.Children.Add(_displayButton);
        menu.PlacementTarget = _displayButton;
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var (preset, title) in new[] { ("auto", "自动"), ("high", "高清"), ("balanced", "均衡"), ("low", "省流") })
            {
                var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = _quality == preset,
                    MinWidth = 158, Padding = new Thickness(8, 6, 12, 6) };
                item.Click += (_, _) =>
                {
                    _quality = preset;
                    RefreshTelemetry();
                    Enqueue(c => c.SetQualityPreset(preset));
                };
                menu.Items.Add(item);
            }
            if (Profile.TargetOs == "ios") return;
            menu.Items.Add(new Separator());
            var resize = new MenuItem
            {
                Header = _stats?.Resize == VncResize.Refused ? "自适应远端分辨率 · 已被远端拒绝" : "自适应远端分辨率",
                IsCheckable = true, IsChecked = _resize && CanResizeRemote, IsEnabled = CanResizeRemote,
                Padding = new Thickness(8, 6, 12, 6)
            };
            resize.Click += (_, _) =>
            {
                _resize = resize.IsChecked;
                if (!_resize) Enqueue(c => c.SetViewport(0, 0, false));
                ScheduleViewport();
            };
            menu.Items.Add(resize);
        };
        menu.Closed += (_, _) => { if (_current != null) { FocusOnMe(); RevealToolbar(); } };
    }

    private void BuildToolbar()
    {
        var items = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        _toolbar.HorizontalAlignment = HorizontalAlignment.Right;
        _toolbar.VerticalAlignment = VerticalAlignment.Center;
        _toolbar.Background = new SolidColorBrush(Color.FromRgb(16, 24, 34));
        _toolbar.BorderBrush = new SolidColorBrush(Color.FromArgb(72, 180, 215, 250));
        _toolbar.BorderThickness = new Thickness(1);
        _toolbar.CornerRadius = new CornerRadius(12);
        _toolbar.Width = 44;
        _toolbar.Margin = new Thickness(0, 10, 10, 10);
        _toolbar.Visibility = Visibility.Collapsed;
        _toolbar.Child = FrostedPanel(items);
        _shortcutMenu = null;

        Button Tool(string glyph, string label, Action action, bool selected = false)
        {
            var button = MakeToolBtn(glyph, label, () => { action(); FocusOnMe(); });
            button.Focusable = false;
            if (selected)
            {
                button.Foreground = new SolidColorBrush(Color.FromRgb(129, 239, 221));
                button.Background = new SolidColorBrush(Color.FromArgb(132, 12, 107, 97));
            }
            items.Children.Add(button);
            return button;
        }

        var scale = _scale switch { "fit" => "适应", "fill" => "铺满", _ => "1:1" };
        Tool("\uE9A6", "缩放 · " + scale, () =>
        {
            _scale = _scale switch { "fit" => "fill", "fill" => "original", _ => "fit" };
            ResetZoom();
            RefreshToolbar();
        });
        DisplayMenu(items);
        Tool("\uE7C9", _panning ? "退出平移" : "拖动平移", () =>
        {
            _panning = !_panning;
            UpdateGeometry();
            RefreshToolbar();
        }, _panning);
        Tool("\uE890", _viewOnly ? "只读 · 开" : "只读 · 关", () =>
        {
            ReleaseInput();
            bool value = _viewOnly = !_viewOnly;
            Enqueue(c => c.ViewOnly = value);
            ScheduleViewport();
            UpdateCursor();
            RefreshToolbar();
        }, _viewOnly);
        items.Children.Add(MakeToolDivider());
        Tool("\uE895", _sync ? "剪贴板同步 · 开" : "剪贴板同步 · 关", () =>
        {
            bool value = _sync = !_sync;
            _sequence = ClipboardSequence();
            Enqueue(c => c.ClipboardSync = value);
            RefreshToolbar();
        }, _sync);
        if (Profile.Tunneled) Tool("\uE8B7", "文件传输 (SFTP)", OpenFiles);
        if (!_viewOnly)
        {
            Tool("\uE8C8", "发送剪贴板", () => SendClipboard(false));
            var shortcuts = Shortcuts();
            if (Profile.TargetOs == "ios")
            {
                string[] glyphs = ["\uE80F", "\uE7E8", "\uE77F"];
                for (var i = 0; i < shortcuts.Count; i++)
                    Tool(glyphs[i], shortcuts[i].Label, shortcuts[i].Action);
            }
            else
            {
                var menu = new ContextMenu { Placement = PlacementMode.Left };
                foreach (var (label, action) in shortcuts)
                {
                    var item = new MenuItem { Header = label, MinWidth = 134, Padding = new Thickness(8, 6, 12, 6) };
                    item.Click += (_, _) => action();
                    menu.Items.Add(item);
                }
                var keyboard = MakeToolBtn("\uE765", Profile.OsLabel + " 快捷键", () => menu.IsOpen = true);
                keyboard.Focusable = false;
                items.Children.Add(keyboard);
                menu.PlacementTarget = keyboard;
                menu.Closed += (_, _) => { if (_current != null) { FocusOnMe(); RevealToolbar(); } };
                _shortcutMenu = menu;
            }
        }
        items.Children.Add(MakeToolDivider());
        Tool("\uE740", ParentWindow is FullScreenWindowView ? "退出全屏" : "进入全屏", () =>
        {
            var svc = IoC.Get<SessionControlService>();
            if (ParentWindow is FullScreenWindowView) svc.MoveSessionToTabWindow(ConnectionId);
            else svc.MoveSessionToFullScreen(ConnectionId);
        });
        _infoButton = Tool("\uE946", "连接信息", () => MessageBox.Show(Window.GetWindow(this),
            $"{Profile.Name} · {(Profile.Tunneled ? "SSH 隧道" : "TCP")}\n{Profile.Address}\n{EffectiveStats}\n\nCtrl + 滚轮缩放，Shift + 滚轮横向滚动。\n指针移到右边缘可唤出工具栏。",
            "VNC", MessageBoxButton.OK, MessageBoxImage.Information));
        Tool("\uE72C", "重新连接", ReConn);
        RefreshTelemetry();
    }

    private Grid FrostedPanel(StackPanel items)
    {
        // Sample only the strip beneath the visible toolbar. The image stays on the compositor.
        var brush = new VisualBrush(_canvas) { ViewboxUnits = BrushMappingMode.Absolute, AutoLayoutContent = false };
        var panel = new Grid();
        panel.Children.Add(new Border { Background = brush, Effect = new BlurEffect { Radius = 10 } });
        panel.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(202, 16, 24, 34)) });
        panel.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 6, 0, 6), Content = items, Focusable = false
        });
        panel.LayoutUpdated += (_, _) =>
        {
            if (!panel.IsVisible || !panel.IsArrangeValid || !panel.IsDescendantOf(this)) return;
            var region = new Rect(panel.TranslatePoint(new Point(), _canvas), panel.RenderSize);
            if (brush.Viewbox == region) return;
            brush.Viewbox = region;
            panel.Clip = new RectangleGeometry(new Rect(panel.RenderSize), 11, 11);
        };
        return panel;
    }
}

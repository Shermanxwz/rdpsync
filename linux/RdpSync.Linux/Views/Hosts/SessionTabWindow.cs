// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using RdpSync.Linux.Core.Ssh;
using RdpSync.Linux.Core.Sync;
using RdpSync.Linux.Core.Vnc;

namespace RdpSync.Linux.Views.Hosts;

/// <summary>
/// Unified multi-tab session window (1:1 aligned with Windows TabWindowView + FullscreenFloatingOrbWindow)
/// hosting VNC, SSH Terminal, SFTP Explorer (and future M3 Scrcpy / M4 FreeRDP tabs).
/// </summary>
public sealed class SessionTabWindow : Window
{
    private readonly RdpSyncWorkspace _workspace;
    private readonly List<SessionHostBase> _tabs = new();
    private SessionHostBase? _activeTab;

    private readonly Border _rootSurface;
    private readonly Border _topTabBar;
    private readonly StackPanel _tabStripPanel;
    private readonly ComboBox _quickSwitchCombo;
    private readonly Border _hostContainer;

    // Fullscreen Floating Orb + In-Surface Visual Mirror (for zero-occlusion rendering & Xvfb screenshots)
    private FullscreenFloatingOrbWindow? _floatingOrbWindow;
    private readonly Canvas _fullscreenOrbMirrorLayer;
    private bool _isFullscreenActive;
    private bool _isOrbMenuMirroredOpen;
    private WindowState _preFullscreenWindowState = WindowState.Normal;

    // Security & Confirmation Overlays
    private readonly Border _sshTrustModalOverlay;
    private readonly Border _sshTrustCardBorder;
    private readonly TextBlock _sshTrustHeaderBadge;
    private readonly TextBlock _sshTrustTitle;
    private readonly TextBlock _sshTrustHostLabel;
    private readonly TextBlock _sshTrustWarningDesc;
    private readonly Border _sshOldFingerprintBox;
    private readonly TextBlock _sshOldFingerprintText;
    private readonly TextBlock _sshNewFingerprintCaption;
    private readonly TextBlock _sshNewFingerprintText;
    private readonly Button _sshTrustRejectBtn;
    private readonly Button _sshTrustAcceptBtn;
    private SshHostKeyChallenge? _pendingHostKeyChallenge;
    private TaskCompletionSource<string?>? _pendingHostKeyTcs;

    private readonly Border _closeConfirmOverlay;
    private readonly TextBlock _closeConfirmText;
    private Action? _pendingCloseAction;

    public bool BypassCloseConfirmation { get; set; }
    public Border CaptureSurface => _rootSurface;
    public IReadOnlyList<SessionHostBase> Sessions => _tabs;
    public SessionHostBase? ActiveSession => _activeTab;
    public bool IsSessionFullscreen => _isFullscreenActive;
    public FullscreenFloatingOrbWindow? FloatingOrbWindow => _floatingOrbWindow;
    public SshHostKeyChallenge? PendingHostKeyChallenge => _pendingHostKeyChallenge;

    public SessionTabWindow(RdpSyncWorkspace workspace)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));

        var cfg = workspace.ConfigService.Current;
        Title = "RdpSync 会话工作台";
        Width = Math.Clamp(cfg.SessionWindowWidth, 720, 3840);
        Height = Math.Clamp(cfg.SessionWindowHeight, 480, 2160);
        MinWidth = 640;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Inter, Noto Sans CJK SC, Noto Sans CJK TC, WenQuanYi Micro Hei, Sans-Serif");

        this[!Window.BackgroundProperty] = this.GetResourceObservable("AppBackgroundBrush").ToBinding();
        this[!Window.ForegroundProperty] = this.GetResourceObservable("AppTextBrush").ToBinding();

        ApplyWindowStyles();

        // 1. Top Session Tab Bar
        _tabStripPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var tabScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _tabStripPanel,
        };

        _quickSwitchCombo = new ComboBox
        {
            Width = 170,
            FontSize = 12,
            PlaceholderText = "快速切换会话…",
            VerticalAlignment = VerticalAlignment.Center,
        };
        _quickSwitchCombo.SelectionChanged += (_, _) =>
        {
            int idx = _quickSwitchCombo.SelectedIndex;
            if (idx >= 0 && idx < _tabs.Count && !ReferenceEquals(_tabs[idx], _activeTab))
                ActivateTab(_tabs[idx]);
        };

        var rightBarControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        rightBarControls.Children.Add(_quickSwitchCombo);
        rightBarControls.Children.Add(MakeTopButton("↻ 重连", () => _activeTab?.ReconnectSession()));
        rightBarControls.Children.Add(MakeTopButton("⛶ 全屏", ToggleFullscreen, primary: true));
        rightBarControls.Children.Add(MakeTopButton("✕ 关闭标签", () =>
        {
            if (_activeTab != null) RequestCloseTab(_activeTab);
        }));

        var tabBarGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        tabBarGrid.Children.Add(tabScroll);
        Grid.SetColumn(rightBarControls, 1);
        tabBarGrid.Children.Add(rightBarControls);

        _topTabBar = new Border
        {
            Padding = new Thickness(12, 7),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = tabBarGrid,
        };
        _topTabBar[!Border.BackgroundProperty] = this.GetResourceObservable("AppTopBarBrush").ToBinding();
        _topTabBar[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        // 2. Host Content Container
        _hostContainer = new Border();

        // 3. Fullscreen Floating Orb Mirror Layer (renders orb & expanded dark menu onto window visual tree when fullscreen)
        _fullscreenOrbMirrorLayer = new Canvas
        {
            IsVisible = false,
            IsHitTestVisible = true,
        };

        // 4. SSH TOFU First-Use / High-Risk Key-Change Modal Overlay
        _sshTrustHeaderBadge = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeight.Bold,
        };
        _sshTrustTitle = new TextBlock
        {
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            TextWrapping = TextWrapping.Wrap,
        };
        _sshTrustHostLabel = new TextBlock
        {
            FontSize = 14.5,
            FontWeight = FontWeight.SemiBold,
        };
        _sshTrustWarningDesc = new TextBlock
        {
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
        };

        _sshOldFingerprintText = new TextBlock
        {
            FontFamily = new FontFamily("JetBrains Mono, DejaVu Sans Mono, Monospace"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        _sshOldFingerprintBox = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = "本机已保存原指纹 (Previously Pinned Key)", FontSize = 11.5, FontWeight = FontWeight.SemiBold },
                    _sshOldFingerprintText,
                },
            },
        };
        _sshOldFingerprintBox[!Border.BackgroundProperty] = this.GetResourceObservable("AppSurfaceHighBrush").ToBinding();

        _sshNewFingerprintCaption = new TextBlock { FontSize = 11.5, FontWeight = FontWeight.SemiBold };
        _sshNewFingerprintText = new TextBlock
        {
            FontFamily = new FontFamily("JetBrains Mono, DejaVu Sans Mono, Monospace"),
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var newFpBox = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Spacing = 4,
                Children = { _sshNewFingerprintCaption, _sshNewFingerprintText },
            },
        };
        newFpBox[!Border.BackgroundProperty] = this.GetResourceObservable("AppSurfaceHighBrush").ToBinding();

        _sshTrustRejectBtn = new Button
        {
            Content = "取消连接",
            Padding = new Thickness(14, 7),
            CornerRadius = new CornerRadius(8),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        };
        _sshTrustRejectBtn.Click += (_, _) => RejectPendingHostKeyPrompt();

        _sshTrustAcceptBtn = new Button
        {
            Content = "信任并连接",
            Padding = new Thickness(16, 7),
            CornerRadius = new CornerRadius(8),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        };
        _sshTrustAcceptBtn.Click += (_, _) => ApprovePendingHostKeyPrompt();

        _sshTrustCardBorder = new Border
        {
            MaxWidth = 540,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(2),
            Padding = new Thickness(24, 20),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    _sshTrustHeaderBadge,
                    _sshTrustTitle,
                    _sshTrustHostLabel,
                    _sshTrustWarningDesc,
                    _sshOldFingerprintBox,
                    newFpBox,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 6, 0, 0),
                        Children = { _sshTrustRejectBtn, _sshTrustAcceptBtn },
                    },
                },
            },
        };

        _sshTrustModalOverlay = new Border
        {
            IsVisible = false,
            Padding = new Thickness(20),
            Child = _sshTrustCardBorder,
        };
        _sshTrustModalOverlay[!Border.BackgroundProperty] = this.GetResourceObservable("AppScrimBrush").ToBinding();

        // 5. Close Active Session Confirmation Overlay
        _closeConfirmText = new TextBlock
        {
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
        };
        _closeConfirmText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

        _closeConfirmOverlay = new Border { IsVisible = false };
        var cancelCloseBtn = MakeTopButton("继续保持会话", () =>
        {
            _pendingCloseAction = null;
            _closeConfirmOverlay.IsVisible = false;
        });
        var confirmCloseBtn = MakeTopButton("确认断开并关闭", () =>
        {
            var act = _pendingCloseAction;
            _pendingCloseAction = null;
            _closeConfirmOverlay.IsVisible = false;
            act?.Invoke();
        }, danger: true);

        var closeCard = new Border
        {
            MaxWidth = 440,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(22, 18),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "确认关闭活动远程会话？", FontSize = 16.5, FontWeight = FontWeight.Bold },
                    _closeConfirmText,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { cancelCloseBtn, confirmCloseBtn },
                    },
                },
            },
        };
        closeCard[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
        closeCard[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();

        _closeConfirmOverlay.Child = closeCard;
        _closeConfirmOverlay[!Border.BackgroundProperty] = this.GetResourceObservable("AppScrimBrush").ToBinding();

        var mainGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        mainGrid.Children.Add(_topTabBar);
        Grid.SetRow(_hostContainer, 1);
        mainGrid.Children.Add(_hostContainer);

        _rootSurface = new Border
        {
            Child = new Grid
            {
                Children =
                {
                    mainGrid,
                    _fullscreenOrbMirrorLayer,
                    _sshTrustModalOverlay,
                    _closeConfirmOverlay,
                },
            },
        };
        _rootSurface[!Border.BackgroundProperty] = this.GetResourceObservable("AppBackgroundBrush").ToBinding();

        Content = _rootSurface;

        SizeChanged += (_, e) =>
        {
            if (!_isFullscreenActive && WindowState == WindowState.Normal && e.NewSize.Width >= 640 && e.NewSize.Height >= 420)
            {
                _workspace.ConfigService.Current.SessionWindowWidth = (int)Math.Round(e.NewSize.Width);
                _workspace.ConfigService.Current.SessionWindowHeight = (int)Math.Round(e.NewSize.Height);
                _workspace.ConfigService.Save();
            }
            if (_isFullscreenActive)
                RebuildFullscreenOrbMirror();
        };
    }

    private void ApplyWindowStyles()
    {
        var cardBtnStyle = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.Class(Avalonia.Styling.Selectors.OfType(null, typeof(Button)), "cardBtn"));
        cardBtnStyle.Setters.Add(new Avalonia.Styling.Setter(Button.CornerRadiusProperty, new CornerRadius(6)));
        cardBtnStyle.Setters.Add(new Avalonia.Styling.Setter(Button.BorderThicknessProperty, new Thickness(1)));

        var connectBtnStyle = new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.Class(Avalonia.Styling.Selectors.OfType(null, typeof(Button)), "cardConnectBtn"));
        connectBtnStyle.Setters.Add(new Avalonia.Styling.Setter(Button.CornerRadiusProperty, new CornerRadius(6)));
        connectBtnStyle.Setters.Add(new Avalonia.Styling.Setter(Button.FontWeightProperty, FontWeight.SemiBold));

        Styles.Add(cardBtnStyle);
        Styles.Add(connectBtnStyle);
    }

    private Button MakeTopButton(string label, Action onClick, bool primary = false, bool danger = false)
    {
        var b = new Button
        {
            Content = label,
            Padding = new Thickness(10, 5),
            FontSize = 12,
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(primary || danger ? 0 : 1),
            FontWeight = primary || danger ? FontWeight.SemiBold : FontWeight.Normal,
        };
        if (primary)
        {
            b[!Button.BackgroundProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();
            b[!Button.ForegroundProperty] = this.GetResourceObservable("AppOnPrimaryBrush").ToBinding();
        }
        else if (danger)
        {
            b[!Button.BackgroundProperty] = this.GetResourceObservable("AppErrorContainerBrush").ToBinding();
            b[!Button.ForegroundProperty] = this.GetResourceObservable("AppOnErrorContainerBrush").ToBinding();
        }
        else
        {
            b[!Button.BackgroundProperty] = this.GetResourceObservable("AppSurfaceHighBrush").ToBinding();
            b[!Button.ForegroundProperty] = this.GetResourceObservable("AppTextBrush").ToBinding();
            b[!Button.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();
        }
        b.Click += (_, _) => onClick();
        return b;
    }

    public void AddAndStartSession(SessionHostBase host)
    {
        ArgumentNullException.ThrowIfNull(host);
        host.RequestToggleFullscreen = ToggleFullscreen;
        host.HostKeyReviewer = PromptSshHostKeyReviewAsync;
        host.RequestOpenSftpTab = sshProfile =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                var sftpHost = new SshSftpTabHost(_workspace, sshProfile);
                AddAndStartSession(sftpHost);
            });
        };
        host.MetadataChanged += (_, _) => Dispatcher.UIThread.Post(RebuildTabStrip);

        _tabs.Add(host);
        ActivateTab(host);
        host.StartSession();
    }

    public void ActivateTab(SessionHostBase host)
    {
        if (!_tabs.Contains(host)) return;
        _activeTab = host;
        _hostContainer.Child = host;
        Title = $"{host.TabTitle} — RdpSync";
        RebuildTabStrip();
        if (_isFullscreenActive)
            RebuildFullscreenOrbMirror();
        Dispatcher.UIThread.Post(host.FocusSessionSurface);
    }

    public void RequestCloseTab(SessionHostBase host, bool force = false)
    {
        if (!_tabs.Contains(host)) return;
        if (!force
            && !BypassCloseConfirmation
            && host.IsSessionActive
            && _workspace.ConfigService.Current.ConfirmBeforeClosingSession)
        {
            _closeConfirmText.Text = $"会话“{host.TabTitle}”当前仍处于活动连接状态，确定断开并关闭此标签页吗？";
            _pendingCloseAction = () => CloseTabImmediate(host);
            _closeConfirmOverlay.IsVisible = true;
            return;
        }
        CloseTabImmediate(host);
    }

    public void CloseTabImmediate(SessionHostBase host)
    {
        int idx = _tabs.IndexOf(host);
        if (idx < 0) return;
        _tabs.RemoveAt(idx);
        host.Dispose();

        if (_tabs.Count == 0)
        {
            ExitFullscreen();
            BypassCloseConfirmation = true;
            Close();
            return;
        }

        var next = _tabs[Math.Clamp(idx - 1, 0, _tabs.Count - 1)];
        ActivateTab(next);
    }

    private void RebuildTabStrip()
    {
        _tabStripPanel.Children.Clear();
        bool showIcons = _workspace.ConfigService.Current.ShowSessionIconInSessionWindow;

        foreach (var tab in _tabs)
        {
            bool active = ReferenceEquals(tab, _activeTab);
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (showIcons)
            {
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1),
                    Background = new SolidColorBrush(Color.Parse(active ? "#FF00382F" : "#FF263338")),
                    Child = new TextBlock
                    {
                        Text = tab.ProtocolBadge,
                        FontSize = 10.5,
                        FontWeight = FontWeight.Bold,
                        Foreground = new SolidColorBrush(Color.Parse("#FFA4F2E2")),
                    },
                };
                row.Children.Add(badge);
            }

            row.Children.Add(new TextBlock
            {
                Text = tab.TabTitle,
                FontSize = 12.5,
                FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                MaxWidth = 180,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var closeBtn = new Button
            {
                Content = "✕",
                Padding = new Thickness(4, 0),
                FontSize = 11,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var captured = tab;
            closeBtn.Click += (_, e) =>
            {
                e.Handled = true;
                RequestCloseTab(captured);
            };
            row.Children.Add(closeBtn);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 5),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = row,
            };

            if (active)
            {
                pill[!Border.BackgroundProperty] = this.GetResourceObservable("AppPrimaryContainerBrush").ToBinding();
                pill[!Border.BorderBrushProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();
            }
            else
            {
                pill[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
                pill[!Border.BorderBrushProperty] = this.GetResourceObservable("AppBorderBrush").ToBinding();
            }

            pill.PointerPressed += (_, _) => ActivateTab(captured);
            _tabStripPanel.Children.Add(pill);
        }

        _quickSwitchCombo.ItemsSource = _tabs.Select(t => $"[{t.ProtocolBadge}] {t.TabTitle} ({t.StatusText})").ToArray();
        _quickSwitchCombo.SelectedIndex = _activeTab != null ? _tabs.IndexOf(_activeTab) : -1;
    }

    // ==================== FULLSCREEN + FLOATING ORB ====================

    public void ToggleFullscreen()
    {
        if (_isFullscreenActive) ExitFullscreen();
        else EnterFullscreen();
    }

    public void EnterFullscreen()
    {
        if (_isFullscreenActive) return;
        _isFullscreenActive = true;
        _preFullscreenWindowState = WindowState;
        _topTabBar.IsVisible = false;
        WindowState = WindowState.FullScreen;

        _floatingOrbWindow?.DetachAndClose();
        _floatingOrbWindow = new FullscreenFloatingOrbWindow(
            ownerWindow: this,
            configService: _workspace.ConfigService,
            onExitFullscreen: ExitFullscreen,
            getReconnect: () => _activeTab != null ? _activeTab.ReconnectSession : null,
            getSendCtrlAltDel: () => _activeTab?.GetSendCtrlAltDelAction(),
            getExtraActions: () => _activeTab?.GetExtraOrbActions() ?? Array.Empty<(string, Action)>(),
            onDisconnectAndClose: () =>
            {
                if (_activeTab != null)
                {
                    ExitFullscreen();
                    CloseTabImmediate(_activeTab);
                }
            })
        {
            MenuVisibilityMirrorCallback = open =>
            {
                _isOrbMenuMirroredOpen = open;
                RebuildFullscreenOrbMirror();
            },
        };

        _floatingOrbWindow.AttachAndShow();
        _fullscreenOrbMirrorLayer.IsVisible = true;
        RebuildFullscreenOrbMirror();
    }

    public void ExitFullscreen()
    {
        if (!_isFullscreenActive) return;
        _isFullscreenActive = false;
        _isOrbMenuMirroredOpen = false;
        _fullscreenOrbMirrorLayer.IsVisible = false;
        _floatingOrbWindow?.DetachAndClose();
        _floatingOrbWindow = null;
        _topTabBar.IsVisible = true;
        WindowState = _preFullscreenWindowState == WindowState.FullScreen ? WindowState.Normal : _preFullscreenWindowState;
    }

    public void OpenFullscreenOrbMenu()
    {
        if (!_isFullscreenActive) EnterFullscreen();
        _isOrbMenuMirroredOpen = true;
        _floatingOrbWindow?.OpenOrbMenu();
        RebuildFullscreenOrbMirror();
    }

    private void RebuildFullscreenOrbMirror()
    {
        _fullscreenOrbMirrorLayer.Children.Clear();
        if (!_isFullscreenActive || _floatingOrbWindow == null) return;

        double w = Bounds.Width > 0 ? Bounds.Width : Width;
        double h = Bounds.Height > 0 ? Bounds.Height : Height;
        var (orbX, orbY) = _floatingOrbWindow.ComputeOwnerLocalOrbPosition(w, h);

        var orbCircle = new Border
        {
            Width = FullscreenFloatingOrbWindow.OrbDiameter,
            Height = FullscreenFloatingOrbWindow.OrbDiameter,
            CornerRadius = new CornerRadius(FullscreenFloatingOrbWindow.OrbDiameter / 2.0),
            Background = new SolidColorBrush(Color.Parse("#E60F172A")),
            BorderBrush = new SolidColorBrush(Color.Parse("#FF10B981")),
            BorderThickness = new Thickness(1.6),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new TextBlock
            {
                Text = "⊞",
                FontSize = 16,
                FontWeight = FontWeight.Bold,
                Foreground = new SolidColorBrush(Color.Parse("#FFE2E8F0")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        orbCircle.PointerPressed += (_, e) =>
        {
            _isOrbMenuMirroredOpen = !_isOrbMenuMirroredOpen;
            RebuildFullscreenOrbMirror();
            e.Handled = true;
        };

        Canvas.SetLeft(orbCircle, orbX + 7);
        Canvas.SetTop(orbCircle, orbY + 7);
        _fullscreenOrbMirrorLayer.Children.Add(orbCircle);

        if (_isOrbMenuMirroredOpen)
        {
            var menuStack = new StackPanel { Spacing = 2 };
            foreach (var spec in _floatingOrbWindow.BuildMenuSpecs())
            {
                var itemBtn = new Button
                {
                    Content = spec.Label,
                    Foreground = new SolidColorBrush(Color.Parse(spec.AccentHex)),
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(12, 7, 16, 7),
                    FontSize = 13,
                    FontWeight = spec.AccentHex == "#FF10B981" ? FontWeight.SemiBold : FontWeight.Medium,
                };
                var act = spec.Action;
                itemBtn.Click += (_, _) =>
                {
                    _isOrbMenuMirroredOpen = false;
                    RebuildFullscreenOrbMirror();
                    act();
                };
                menuStack.Children.Add(itemBtn);
                if (spec.IsSeparatorAfter)
                {
                    menuStack.Children.Add(new Border
                    {
                        Height = 1,
                        Background = new SolidColorBrush(Color.Parse("#FF334155")),
                        Margin = new Thickness(6, 3),
                    });
                }
            }

            var menuCard = new Border
            {
                Width = 212,
                Background = new SolidColorBrush(Color.Parse("#F50F172A")),
                BorderBrush = new SolidColorBrush(Color.Parse("#FF334155")),
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6),
                Child = menuStack,
            };

            double menuX = orbX > w / 2.0 ? Math.Max(12, orbX - 220) : Math.Min(w - 224, orbX + 52);
            double menuY = Math.Clamp(orbY, 12, Math.Max(12, h - 260));
            Canvas.SetLeft(menuCard, menuX);
            Canvas.SetTop(menuCard, menuY);
            _fullscreenOrbMirrorLayer.Children.Add(menuCard);
        }
    }

    // ==================== SSH TOFU & HOST-KEY-CHANGE DIALOG ====================

    public Task<string?> PromptSshHostKeyReviewAsync(SshHostKeyChallenge challenge, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => tcs.TrySetCanceled(ct));

        Dispatcher.UIThread.Post(() =>
        {
            _pendingHostKeyChallenge = challenge;
            _pendingHostKeyTcs = tcs;

            bool changed = challenge.IsKeyChange;
            _sshTrustHostLabel.Text = $"目标主机：{challenge.Endpoint.Label}";

            if (!changed)
            {
                // First-Use TOFU Dialog (08-ssh-first-use.png)
                _sshTrustCardBorder[!Border.BackgroundProperty] = this.GetResourceObservable("AppCardBrush").ToBinding();
                _sshTrustCardBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("AppPrimaryBrush").ToBinding();

                _sshTrustHeaderBadge.Text = "SSH 首次连接安全核验 (TOFU)";
                _sshTrustHeaderBadge.Foreground = new SolidColorBrush(Color.Parse("#FF7DDBC9"));
                _sshTrustTitle.Text = "信任此 SSH 主机？";
                _sshTrustWarningDesc.Text = "首次连接此 SSH 服务器。在您确认下方公钥指纹前，RdpSync 不会向远端发送任何密码或私钥凭据。";
                _sshTrustWarningDesc[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AppSecondaryTextBrush").ToBinding();

                _sshOldFingerprintBox.IsVisible = false;
                _sshNewFingerprintCaption.Text = $"服务器主机指纹 · {challenge.Algorithm}";
                _sshNewFingerprintText.Text = challenge.Fingerprint;
                _sshNewFingerprintText.Foreground = new SolidColorBrush(Color.Parse("#FFA4F2E2"));

                _sshTrustRejectBtn.Content = "取消连接";
                _sshTrustRejectBtn.Background = new SolidColorBrush(Color.Parse("#FF263338"));
                _sshTrustRejectBtn.Foreground = new SolidColorBrush(Color.Parse("#FFE1E9EC"));

                _sshTrustAcceptBtn.Content = "信任并连接";
                _sshTrustAcceptBtn.Background = new SolidColorBrush(Color.Parse("#FF7DDBC9"));
                _sshTrustAcceptBtn.Foreground = new SolidColorBrush(Color.Parse("#FF00382F"));
            }
            else
            {
                // High-Risk Host Key Changed Alert (09-ssh-key-change.png)
                _sshTrustCardBorder.Background = new SolidColorBrush(Color.Parse("#FF2A090D"));
                _sshTrustCardBorder.BorderBrush = new SolidColorBrush(Color.Parse("#FFEF4444"));

                _sshTrustHeaderBadge.Text = "⚠ 高危安全阻断 · HOST KEY VERIFICATION FAILED";
                _sshTrustHeaderBadge.Foreground = new SolidColorBrush(Color.Parse("#FFFCA5A5"));
                _sshTrustTitle.Text = "SSH 主机密钥已变更！";
                _sshTrustTitle.Foreground = new SolidColorBrush(Color.Parse("#FFFFDAD6"));
                _sshTrustWarningDesc.Text = "警告：远端服务器返回的公钥指纹与本机已固定的记录不匹配！可能正在发生中间人劫持攻击 (MITM)，或服务器重装/更换了密钥。RdpSync 已自动阻断凭据发送。";
                _sshTrustWarningDesc.Foreground = new SolidColorBrush(Color.Parse("#FFFECACA"));

                _sshOldFingerprintBox.IsVisible = true;
                _sshOldFingerprintText.Text = challenge.PreviousFingerprint ?? string.Empty;
                _sshNewFingerprintCaption.Text = "服务器当前返回的新指纹 (Unverified New Key)";
                _sshNewFingerprintText.Text = challenge.Fingerprint;
                _sshNewFingerprintText.Foreground = new SolidColorBrush(Color.Parse("#FFF87171"));

                _sshTrustRejectBtn.Content = "立即阻断连接（安全默认）";
                _sshTrustRejectBtn.Background = new SolidColorBrush(Color.Parse("#FFDC2626"));
                _sshTrustRejectBtn.Foreground = Brushes.White;

                _sshTrustAcceptBtn.Content = "确认已更换密钥，替换并连接";
                _sshTrustAcceptBtn.Background = new SolidColorBrush(Color.Parse("#FF3F1D22"));
                _sshTrustAcceptBtn.Foreground = new SolidColorBrush(Color.Parse("#FFFECACA"));
            }

            _sshTrustModalOverlay.IsVisible = true;
        });

        return tcs.Task;
    }

    public void ApprovePendingHostKeyPrompt()
    {
        var challenge = _pendingHostKeyChallenge;
        var tcs = _pendingHostKeyTcs;
        _pendingHostKeyChallenge = null;
        _pendingHostKeyTcs = null;
        _sshTrustModalOverlay.IsVisible = false;
        tcs?.TrySetResult(challenge?.Fingerprint);
    }

    public void RejectPendingHostKeyPrompt()
    {
        var tcs = _pendingHostKeyTcs;
        _pendingHostKeyChallenge = null;
        _pendingHostKeyTcs = null;
        _sshTrustModalOverlay.IsVisible = false;
        tcs?.TrySetResult(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!BypassCloseConfirmation
            && _tabs.Any(t => t.IsSessionActive)
            && _workspace.ConfigService.Current.ConfirmBeforeClosingSession)
        {
            e.Cancel = true;
            _closeConfirmText.Text = $"当前有 {_tabs.Count(t => t.IsSessionActive)} 个活动远程会话正在运行，确定全部断开并关闭会话工作台吗？";
            _pendingCloseAction = () =>
            {
                BypassCloseConfirmation = true;
                Close();
            };
            _closeConfirmOverlay.IsVisible = true;
            return;
        }

        ExitFullscreen();
        foreach (var tab in _tabs.ToArray())
            tab.Dispose();
        _tabs.Clear();
        base.OnClosing(e);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using _1RM.Controls.NoteDisplay;
using _1RM.Model;
using _1RM.Model.Protocol;
using _1RM.Model.Protocol.Base;
using _1RM.Service.DataSource;
using _1RM.Service.DataSource.Model;
using _1RM.Service.Locality;
using _1RM.View.Launcher;
using _1RM.View.ServerView;
using Shawn.Utils;
using Shawn.Utils.Wpf;
using Stylet;

namespace _1RM.View
{
    public class ProtocolBaseViewModel : NotifyPropertyChangedBase
    {
        public DataSourceBase? DataSource => Server.DataSource;
        public string DataSourceName => DataSource?.DataSourceName ?? "";
        private string _dataSourceNameForLauncher = "";
        public string DataSourceNameForLauncher
        {
            get => _dataSourceNameForLauncher;
            set => SetAndNotifyIfChanged(ref _dataSourceNameForLauncher, value);
        }

        private int _customOrder = 0;
        public int CustomOrder
        {
            get => _customOrder;
            set => SetAndNotifyIfChanged(ref _customOrder, value);
        }

        private bool _isReorderMode = false;
        public bool IsReorderMode
        {
            get => _isReorderMode;
            set => SetAndNotifyIfChanged(ref _isReorderMode, value);
        }

        public double KeywordMark = double.MinValue;

        #region Grouped
        public string GroupedOrder
        {
            get
            {
                var i = LocalityListViewService.GroupedOrderGet(dataSourceName: DataSourceName);
                var mark = IoC.Get<DataSourceService>().LocalDataSource == DataSource ? '!' : '#';
                return $"{i}_{mark}_{DataSource}";
            }
        }

        private bool? _groupedIsExpanded = null;
        public bool GroupedIsExpanded
        {
            set
            {
                if (IoC.TryGet<LocalityService>() != null
                    && SetAndNotifyIfChanged(ref _groupedIsExpanded, value))
                {
                    LocalityListViewService.GroupedIsExpandedSet(DataSourceName, value);
                }
            }
            get
            {
                var ret = LocalityListViewService.GroupedIsExpandedGet(DataSourceName);
                _groupedIsExpanded = ret;
                return ret;
            }
        }
        #endregion

        public bool IsEditable { get; private set; } = false;
        public bool IsViewable { get; private set; } = false;

        public string Id => Server.Id;
        public string DisplayName => Server.DisplayName;
        public string SubTitle => Server.SubTitle;
        public string ProtocolDisplayNameInShort => Server.ProtocolDisplayName;

        public string EndpointText
        {
            get
            {
                if (_server is ProtocolBaseWithAddressPort addr)
                {
                    var host = (addr.Address ?? string.Empty).Trim();
                    var port = (addr.Port ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(host)) return _server.SubTitle;
                    return string.IsNullOrEmpty(port) ? host : $"{host}:{port}";
                }
                return _server.SubTitle;
            }
        }

        public string AccountBadgeText
        {
            get
            {
                if (_server is RDP rdp)
                {
                    var user = (rdp.UserName ?? string.Empty).Trim();
                    var domain = (rdp.Domain ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(domain) && !string.IsNullOrEmpty(user))
                        return $"{domain}\\{user}";
                    return string.IsNullOrEmpty(user) ? "未填账户" : user;
                }
                if (_server is ProtocolBaseWithAddressPortUserPwd cred)
                {
                    var user = (cred.UserName ?? string.Empty).Trim();
                    return string.IsNullOrEmpty(user) ? "未填账户" : user;
                }
                return _server.ProtocolDisplayName;
            }
        }

        public string ProtocolSpecText
        {
            get
            {
                if (_server is RDP rdp)
                {
                    if (rdp.RdpWindowResizeMode == ERdpWindowResizeMode.Fixed || rdp.RdpWindowResizeMode == ERdpWindowResizeMode.FixedFullScreen)
                        return $"RDP · {rdp.RdpWidth ?? 1280}×{rdp.RdpHeight ?? 720}";
                    return "RDP · 自适应";
                }
                return _server.ProtocolDisplayName;
            }
        }

        public bool IsPasswordMissing
        {
            get
            {
                if (_server is ProtocolBaseWithAddressPortUserPwd cred)
                {
                    return string.IsNullOrEmpty(cred.Password) && string.IsNullOrEmpty(cred.PrivateKey);
                }
                return false;
            }
        }

        public bool HasCustomIcon => !string.IsNullOrEmpty(_server.IconBase64) && _server.IconImg != null;

        public string TagString { get; private set; } = "";
        public List<Tag> Tags { get; private set; } = new List<Tag>();
        public bool HasTags => Tags.Count > 0;

        public void ReLoadTags()
        {
            Tags = IoC.TryGet<GlobalData>()?.TagList.Where(x => _server.Tags.Contains(x.Name)).OrderBy(x => x.CustomOrder).ThenBy(x => x.Name).ToList() ?? new List<Tag>();
            RaisePropertyChanged(nameof(Tags));
            RaisePropertyChanged(nameof(HasTags));
        }

        private ProtocolBase _server;
        public ProtocolBase Server
        {
            get => _server;
            set
            {
                if (_server != value)
                {
                    _server = value;
                    _server.Tags = _server.Tags.Select(x => x.ToLower()).ToList();

                    if (ConverterNoteToVisibility.IsVisible(_server.Note))
                    {
                        Execute.OnUIThreadSync(() =>
                        {
                            HoverNoteDisplayControl = new NoteIcon(_server);
                        });
                    }
                    LastConnectTime = LocalityConnectRecorder.ConnectTimeGet(_server);
                    TagString = string.Join(" ", _server.Tags.Select(x => "#" + x));
                    RaisePropertyChanged(nameof(TagString));
                    ReLoadTags();
                    RaisePropertyChanged(nameof(Id));
                    RaisePropertyChanged(nameof(DisplayName));
                    RaisePropertyChanged(nameof(SubTitle));
                    RaisePropertyChanged(nameof(ProtocolDisplayNameInShort));
                    RaisePropertyChanged(nameof(EndpointText));
                    RaisePropertyChanged(nameof(AccountBadgeText));
                    RaisePropertyChanged(nameof(ProtocolSpecText));
                    RaisePropertyChanged(nameof(IsPasswordMissing));
                    RaisePropertyChanged(nameof(HasCustomIcon));
                    IsViewable = IsEditable = _server.DataSource?.IsWritable == true;
                    RaisePropertyChanged(nameof(DataSource));
                    RaisePropertyChanged(nameof(IsViewable));
                    RaisePropertyChanged(nameof(IsEditable));
                    LauncherMainTitleViewModel = null;
                    LauncherSubTitleViewModel = null;
                }
                RaisePropertyChanged();
            }
        }

        public ProtocolBaseViewModel(ProtocolBase psb)
        {
            _server = psb;
            Server = psb;
            CustomOrder = LocalityListViewService.Settings.ServerCustomOrder.GetValueOrDefault(psb.Id, 0);

            if (ConverterNoteToVisibility.IsVisible(Server.Note))
            {
                Execute.OnUIThreadSync(() =>
                {
                    HoverNoteDisplayControl = new NoteIcon(this.Server);
                });
            }
        }

        private ServerTitleViewModel? _launcherMainTitleViewModel;
        public ServerTitleViewModel? LauncherMainTitleViewModel
        {
            get => _launcherMainTitleViewModel ??= new ServerTitleViewModel(Server.DisplayName);
            private set => SetAndNotifyIfChanged(ref _launcherMainTitleViewModel, value);
        }

        private ServerTitleViewModel? _launcherSubTitleViewModel = null;
        public ServerTitleViewModel? LauncherSubTitleViewModel
        {
            get => _launcherSubTitleViewModel ??= new ServerTitleViewModel(Server.SubTitle);
            private set => SetAndNotifyIfChanged(ref _launcherSubTitleViewModel, value);
        }

        private NoteIcon? _hoverNoteDisplayControl = null;
        public NoteIcon? HoverNoteDisplayControl
        {
            get => _hoverNoteDisplayControl;
            set => SetAndNotifyIfChanged(ref _hoverNoteDisplayControl, value);
        }

        private bool _isSelected = false;
        public bool IsSelected
        {
            get => _isSelected;
            set => SetAndNotifyIfChanged(ref _isSelected, value);
        }

        private bool _isVisible = true;
        public bool IsVisible
        {
            get => _isVisible;
            private set => SetAndNotifyIfChanged(ref _isVisible, value);
        }

        public virtual void SetIsVisible(bool isVisible)
        {
            IsVisible = isVisible;
        }

        private DateTime _lastConnectTime = DateTime.MinValue;
        public DateTime LastConnectTime
        {
            get => _lastConnectTime;
            set => SetAndNotifyIfChanged(ref _lastConnectTime, value);
        }

        private List<ProtocolAction>? _actions;
        public List<ProtocolAction>? Actions
        {
            get => _actions;
            set => SetAndNotifyIfChanged(ref _actions, value);
        }

        public void ClearActions() => Actions = null;
        public void BuildActions() => Actions = this.GetActions();

        #region CMD

        private RelayCommand? _cmdConnServer;
        public RelayCommand? CmdConnServer
        {
            get
            {
                return _cmdConnServer ??= new RelayCommand(o =>
                {
                    if (IsReorderMode) return;
                    GlobalEventHelper.OnRequestServerConnect?.Invoke(Server, fromView: nameof(MainWindowView));
                });
            }
        }

        private RelayCommand? _cmdEditServer;
        public RelayCommand CmdEditServer
        {
            get
            {
                return _cmdEditServer ??= new RelayCommand((o) =>
                {
                    GlobalEventHelper.OnRequestGoToServerEditPage?.Invoke(server: Server, showAnimation: true);
                });
            }
        }

        private RelayCommand? _cmdPinTop;
        public RelayCommand CmdPinTop => _cmdPinTop ??= new RelayCommand(_ =>
        {
            IoC.TryGet<ServerListPageViewModel>()?.PinServerTop(this);
        });

        private RelayCommand? _cmdMovePrev;
        public RelayCommand CmdMovePrev => _cmdMovePrev ??= new RelayCommand(_ =>
        {
            IoC.TryGet<ServerListPageViewModel>()?.MoveServer(this, -1);
        });

        private RelayCommand? _cmdMoveNext;
        public RelayCommand CmdMoveNext => _cmdMoveNext ??= new RelayCommand(_ =>
        {
            IoC.TryGet<ServerListPageViewModel>()?.MoveServer(this, 1);
        });

        #endregion CMD
    }

    public class ProtocolBaseViewModelDummy : ProtocolBaseViewModel
    {
        public ProtocolBaseViewModelDummy(DataSourceBase source) : base(new Dummy() { DataSource = source })
        {
            base.SetIsVisible(false);
        }

        public override void SetIsVisible(bool isVisible)
        {
            base.SetIsVisible(false);
        }
    }
}
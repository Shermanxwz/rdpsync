using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using _1RM.Model;
using _1RM.Model.Protocol.Base;
using _1RM.Service;
using _1RM.Service.DataSource;
using _1RM.Service.DataSource.DAO;
using _1RM.Service.DataSource.Model;
using _1RM.Service.Locality;
using _1RM.Utils;
using _1RM.Utils.Tracing;
using Shawn.Utils;
using Shawn.Utils.Wpf;
using Stylet;

namespace _1RM.View.ServerView
{
    public partial class ServerListPageViewModel : ServerPageViewModelBase
    {
        #region properties
        private EnumServerViewStatus _currentViewInListPage;
        public EnumServerViewStatus CurrentViewInListPage
        {
            get => _currentViewInListPage;
            set => SetAndNotifyIfChanged(ref _currentViewInListPage, value);
        }

        private bool _isAddToolTipShow = false;
        public bool IsAddToolTipShow
        {
            get => _isAddToolTipShow;
            set
            {
                if (SetAndNotifyIfChanged(ref _isAddToolTipShow, value))
                {
                    RaisePropertyChanged(nameof(IsEmptyState));
                }
            }
        }

        private bool _isReorderMode = false;
        public bool IsReorderMode
        {
            get => _isReorderMode;
            set
            {
                if (RealServerCount < 2) value = false;
                if (SetAndNotifyIfChanged(ref _isReorderMode, value))
                {
                    if (_isReorderMode)
                    {
                        IoC.TryGet<MainWindowViewModel>()?.SetServerOrderBy(EnumServerOrderBy.Custom);
                        ApplySort();
                    }
                    foreach (var vm in VmServerList)
                    {
                        vm.IsReorderMode = _isReorderMode;
                    }
                    IoC.TryGet<MainWindowViewModel>()?.NotifyReorderStateChanged();
                }
            }
        }

        public int RealServerCount => VmServerList.Count(x => x is not ProtocolBaseViewModelDummy);
        public bool IsEmptyState => RealServerCount == 0;
        public bool CanReorder => RealServerCount >= 2;

        private Visibility _briefNoteVisibility;
        public Visibility BriefNoteVisibility
        {
            get => _briefNoteVisibility;
            set
            {
                if (SetAndNotifyIfChanged(ref this._briefNoteVisibility, value))
                {
                    UpdateNote();
                }
            }
        }

        private void UpdateNote()
        {
            Execute.OnUIThread(() =>
            {
                foreach (var item in VmServerList.Where(x => x.HoverNoteDisplayControl != null))
                {
                    if (item.HoverNoteDisplayControl != null)
                    {
                        item.HoverNoteDisplayControl.IsBriefNoteShown = BriefNoteVisibility == Visibility.Visible;
                    }
                }
            });
        }
        #endregion

        public ServerListPageViewModel(DataSourceService sourceService, GlobalData appData) : base(sourceService, appData)
        {
            BriefNoteVisibility = IoC.Get<ConfigurationService>().General.ShowNoteFieldInListView ? Visibility.Visible : Visibility.Collapsed;

            VmServerList.CollectionChanged += (s, e) =>
            {
                RaisePropertyChanged(nameof(IsAnySelected));
                RaisePropertyChanged(nameof(IsSelectedAll));
                RaisePropertyChanged(nameof(SelectedCount));
                RaisePropertyChanged(nameof(RealServerCount));
                RaisePropertyChanged(nameof(IsEmptyState));
                RaisePropertyChanged(nameof(CanReorder));
                if (RealServerCount < 2 && _isReorderMode)
                {
                    IsReorderMode = false;
                }
                IoC.TryGet<MainWindowViewModel>()?.NotifyReorderStateChanged();
            };
        }

        public double NameWidth
        {
            get => LocalityListViewService.Settings.ServerListNameWidth;
            set
            {
                LocalityListViewService.ServerListNameWidthSet(value);
                RaisePropertyChanged();
            }
        }

        public double NoteWidth
        {
            get => LocalityListViewService.Settings.ServerListNoteWidth;
            set
            {
                LocalityListViewService.ServerListNoteWidthSet(value);
                RaisePropertyChanged();
            }
        }

        protected override void OnViewLoaded()
        {
            ApplySort();
            base.OnViewLoaded();
        }

        public List<ProtocolBaseViewModel> GetOrderedRealServers()
        {
            return VmServerList
                .Where(x => x is not ProtocolBaseViewModelDummy)
                .OrderBy(x => x.CustomOrder)
                .ThenBy(x => x.Id, StringComparer.Ordinal)
                .ToList();
        }

        public void PinServerTop(ProtocolBaseViewModel target)
        {
            var ordered = GetOrderedRealServers();
            int idx = ordered.IndexOf(target);
            if (idx <= 0) return;

            ordered.RemoveAt(idx);
            ordered.Insert(0, target);
            CommitCustomOrder(ordered);
        }

        public void MoveServer(ProtocolBaseViewModel target, int delta)
        {
            var ordered = GetOrderedRealServers();
            int idx = ordered.IndexOf(target);
            if (idx < 0) return;

            int newIdx = Math.Clamp(idx + delta, 0, ordered.Count - 1);
            if (newIdx == idx) return;

            ordered.RemoveAt(idx);
            ordered.Insert(newIdx, target);
            CommitCustomOrder(ordered);
        }

        public void CommitCustomOrder(IReadOnlyList<ProtocolBaseViewModel> ordered)
        {
            LocalityListViewService.ServerOrderBySet(EnumServerOrderBy.Custom);
            IoC.TryGet<MainWindowViewModel>()?.SetServerOrderBy(EnumServerOrderBy.Custom);
            LocalityListViewService.ServerCustomOrderSave(ordered);
            ApplySort();
            Execute.OnUIThreadSync(() =>
            {
                if (this.View is ServerListPageView view && view.LvServerCards.ItemsSource != null)
                {
                    CollectionViewSource.GetDefaultView(view.LvServerCards.ItemsSource)?.Refresh();
                }
            });
        }

        public void DeleteServer(string id)
        {
            var viewModel = VmServerList.FirstOrDefault(x => x.Id == id);
            if (viewModel != null)
            {
                DeleteServer(viewModel);
            }
        }

        public void DeleteServer(ProtocolBaseViewModel viewModel)
        {
            Execute.OnUIThreadSync(() =>
            {
                viewModel.PropertyChanged -= VmServerPropertyChanged;
                if (VmServerList.Contains(viewModel))
                {
                    VmServerList.Remove(viewModel);
                }
                VmServerListDummyNode();
            });
        }

        public void VmServerListDummyNode()
        {
            var dummiesNeedToAdd = new List<ProtocolBaseViewModelDummy>();
            var dummiesNeedToRemove = new List<ProtocolBaseViewModelDummy>();

            if (SourceService.LocalDataSource != null)
            {
                if (VmServerList.All(x => x.DataSource != SourceService.LocalDataSource))
                {
                    dummiesNeedToAdd.Add(new ProtocolBaseViewModelDummy(SourceService.LocalDataSource!));
                }
                else if (VmServerList.Any(x => x.DataSource == SourceService.LocalDataSource && x is not ProtocolBaseViewModelDummy)
                         && VmServerList.FirstOrDefault(x => x.DataSource == SourceService.LocalDataSource && x is ProtocolBaseViewModelDummy) is ProtocolBaseViewModelDummy dummy)
                {
                    dummiesNeedToRemove.Add(dummy);
                }
            }

            foreach (var source in SourceService.AdditionalSources)
            {
                if (VmServerList.All(x => x.DataSource != source.Value))
                {
                    dummiesNeedToAdd.Add(new ProtocolBaseViewModelDummy(source.Value));
                }
                else if (VmServerList.Any(x => x.DataSource == source.Value && x is not ProtocolBaseViewModelDummy)
                         && VmServerList.FirstOrDefault(x => x.DataSource == source.Value && x is ProtocolBaseViewModelDummy) is ProtocolBaseViewModelDummy dummy)
                {
                    dummiesNeedToRemove.Add(dummy);
                }
            }

            bool shouldShowTooltip = !VmServerList.Any(x => x is not ProtocolBaseViewModelDummy)
                                     && !IoC.Get<ConfigurationService>().AdditionalDataSource.Any();

            if (dummiesNeedToAdd.Any() || dummiesNeedToRemove.Any() || IsAddToolTipShow != shouldShowTooltip)
            {
                Execute.OnUIThreadSync(() =>
                {
                    foreach (var dummy in dummiesNeedToRemove)
                        VmServerList.Remove(dummy);
                    foreach (var dummy in dummiesNeedToAdd)
                        VmServerList.Add(dummy);
                    IsAddToolTipShow = shouldShowTooltip;
                });
            }

            ApplySort();
        }

        public sealed override void BuildView()
        {
            lock (this)
            {
                var list = AppData.VmItemList.ToList();
                Execute.OnUIThread(() =>
                {
                    foreach (var vs in VmServerList)
                    {
                        vs.PropertyChanged -= VmServerPropertyChanged;
                    }

                    // Ensure stable CustomOrder indices exist for all items
                    var newList = list
                        .OrderBy(x => LocalityListViewService.Settings.ServerCustomOrder.TryGetValue(x.Id, out var ord) ? ord : int.MaxValue)
                        .ThenBy(x => x.CustomOrder)
                        .ThenBy(x => x.Id, StringComparer.Ordinal)
                        .ToList();

                    for (int i = 0; i < newList.Count; i++)
                    {
                        newList[i].CustomOrder = i;
                        newList[i].IsReorderMode = _isReorderMode;
                    }

                    VmServerList.Clear();
                    foreach (var item in newList)
                    {
                        VmServerList.Add(item);
                    }

                    SelectedServerViewModel = null;
                    foreach (var vs in VmServerList)
                    {
                        vs.IsSelected = false;
                        vs.PropertyChanged += VmServerPropertyChanged;
                    }

                    RaisePropertyChanged(nameof(IsAnySelected));
                    RaisePropertyChanged(nameof(IsSelectedAll));
                    RaisePropertyChanged(nameof(SelectedCount));
                    RaisePropertyChanged(nameof(RealServerCount));
                    RaisePropertyChanged(nameof(IsEmptyState));
                    RaisePropertyChanged(nameof(CanReorder));
                    UpdateNote();

                    VmServerListDummyNode();
                    ApplySort();
                    CalcServerVisibleAndRefresh(true);
                    IoC.TryGet<MainWindowViewModel>()?.NotifyReorderStateChanged();
                });
            }
        }

        public override void ClearSelection()
        {
            foreach (var item in VmServerList)
            {
                item.IsSelected = false;
            }

            if (this.View is ServerListPageView view)
            {
                view.RefreshHeaderCheckBox();
            }
        }

        private EnumServerOrderBy _serverOrderBy;
        public EnumServerOrderBy ServerOrderBy
        {
            get => _serverOrderBy;
            set => SetAndNotifyIfChanged(ref this._serverOrderBy, value);
        }

        public override void ApplySort()
        {
            var mvm = IoC.TryGet<MainWindowViewModel>();
            var orderBy = mvm?.ServerOrderBy ?? LocalityListViewService.Settings.ServerOrderBy;
            ServerOrderBy = orderBy;
            if (this.View is ServerListPageView v)
            {
                Execute.OnUIThreadSync(() =>
                {
                    if (CollectionViewSource.GetDefaultView(v.LvServerCards.ItemsSource) is not ListCollectionView cvs) return;

                    string propertyName = "";
                    var direction = ListSortDirection.Ascending;
                    switch (orderBy)
                    {
                        case EnumServerOrderBy.IdAsc:
                            propertyName = nameof(ProtocolBaseViewModel.Id);
                            direction = ListSortDirection.Ascending;
                            break;
                        case EnumServerOrderBy.Custom:
                            propertyName = nameof(ProtocolBaseViewModel.CustomOrder);
                            direction = ListSortDirection.Ascending;
                            break;
                        case EnumServerOrderBy.ProtocolAsc:
                            propertyName = nameof(ProtocolBaseViewModel.ProtocolDisplayNameInShort);
                            direction = ListSortDirection.Ascending;
                            break;
                        case EnumServerOrderBy.ProtocolDesc:
                            propertyName = nameof(ProtocolBaseViewModel.ProtocolDisplayNameInShort);
                            direction = ListSortDirection.Descending;
                            break;
                        case EnumServerOrderBy.NameAsc:
                            propertyName = nameof(ProtocolBaseViewModel.DisplayName);
                            direction = ListSortDirection.Ascending;
                            break;
                        case EnumServerOrderBy.NameDesc:
                            propertyName = nameof(ProtocolBaseViewModel.DisplayName);
                            direction = ListSortDirection.Descending;
                            break;
                        case EnumServerOrderBy.AddressAsc:
                            propertyName = nameof(ProtocolBaseViewModel.SubTitle);
                            direction = ListSortDirection.Ascending;
                            break;
                        case EnumServerOrderBy.AddressDesc:
                            propertyName = nameof(ProtocolBaseViewModel.SubTitle);
                            direction = ListSortDirection.Descending;
                            break;
                        default:
                            propertyName = nameof(ProtocolBaseViewModel.CustomOrder);
                            direction = ListSortDirection.Ascending;
                            break;
                    }

                    cvs.CustomSort = null;
                    cvs.SortDescriptions.Clear();
                    if (propertyName == nameof(ProtocolBaseViewModel.SubTitle))
                    {
                        cvs.CustomSort = new SubTitleSortByNaturalIp(direction == ListSortDirection.Ascending);
                    }
                    else
                    {
                        cvs.SortDescriptions.Add(new SortDescription(nameof(ProtocolBaseViewModel.GroupedOrder), ListSortDirection.Ascending));
                        cvs.SortDescriptions.Add(new SortDescription(propertyName, direction));
                    }

                    if (cvs.GroupDescriptions.Count == 0 && SourceService.AdditionalSources.Count > 0)
                    {
                        cvs.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ProtocolBase.DataSource)));
                    }
                    if (cvs.GroupDescriptions.Count > 0 && SourceService.AdditionalSources.Count == 0)
                    {
                        cvs.GroupDescriptions.Clear();
                    }
                });
            }
        }

        private bool _isRefreshScheduled = false;
        private readonly object _refreshLock = new object();

        public sealed override void CalcServerVisibleAndRefresh(bool force = false, bool matchSubTitle = true)
        {
            base.CalcServerVisibleAndRefresh(force, matchSubTitle);

            lock (_refreshLock)
            {
                if (_isRefreshScheduled) return;
                _isRefreshScheduled = true;
            }

            Execute.OnUIThread(() =>
            {
                try
                {
                    if (this.View is ServerListPageView view && view.LvServerCards.ItemsSource != null)
                        CollectionViewSource.GetDefaultView(view.LvServerCards.ItemsSource).Refresh();
                }
                finally
                {
                    lock (_refreshLock)
                    {
                        _isRefreshScheduled = false;
                    }
                }
            });
        }

        #region Commands

        private RelayCommand? _cmdToggleReorderMode;
        public RelayCommand CmdToggleReorderMode => _cmdToggleReorderMode ??= new RelayCommand(_ =>
        {
            IsReorderMode = !IsReorderMode;
        });

        private RelayCommand? _cmdOpenWebDavSettings;
        public RelayCommand CmdOpenWebDavSettings => _cmdOpenWebDavSettings ??= new RelayCommand(_ =>
        {
            IoC.TryGet<MainWindowViewModel>()?.OpenWebDavDialog();
        });

        private DateTime _lastCmdReOrder = DateTime.MinValue;
        private RelayCommand? _cmdReOrder;
        public RelayCommand CmdReOrder
        {
            get
            {
                return _cmdReOrder ??= new RelayCommand((o) =>
                {
                    if ((DateTime.Now - _lastCmdReOrder).TotalMilliseconds < 200)
                        return;
                    _lastCmdReOrder = DateTime.Now;
                    IoC.Get<MainWindowViewModel>().SetServerOrderBy(o);
                    ApplySort();
                });
            }
        }

        #endregion

        #region NoteField

        private RelayCommand? _cmdHideNoteField;
        public RelayCommand CmdHideNoteField
        {
            get
            {
                return _cmdHideNoteField ??= new RelayCommand((o) =>
                {
                    IoC.Get<ConfigurationService>().General.ShowNoteFieldInListView = false;
                    IoC.Get<ConfigurationService>().Save();
                    BriefNoteVisibility = Visibility.Collapsed;
                });
            }
        }

        private RelayCommand? _cmdShowNoteField;
        public RelayCommand CmdShowNoteField
        {
            get
            {
                return _cmdShowNoteField ??= new RelayCommand((o) =>
                {
                    IoC.Get<ConfigurationService>().General.ShowNoteFieldInListView = true;
                    IoC.Get<ConfigurationService>().Save();
                    BriefNoteVisibility = Visibility.Visible;
                });
            }
        }

        #endregion

        private RelayCommand? _cmdRefreshDataSource;
        public RelayCommand CmdRefreshDataSource
        {
            get
            {
                return _cmdRefreshDataSource ??= new RelayCommand((o) =>
                {
                    if (o is DataSourceBase dataSource)
                    {
                        if (dataSource.Status != EnumDatabaseStatus.OK)
                        {
                            dataSource.ReconnectTime = DateTime.MinValue;
                        }
                        else
                        {
                            AppData.CheckUpdateTime = DateTime.MinValue;
                        }
                    }
                });
            }
        }
    }
}
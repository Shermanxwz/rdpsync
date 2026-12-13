using _1RM.Controls.NoteDisplay;
using _1RM.Model;
using _1RM.Service.DataSource;
using _1RM.Service.DataSource.Model;
using _1RM.Service.Locality;
using _1RM.Utils;
using _1RM.Utils.Tracing;
using Stylet;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace _1RM.View.ServerView
{
    public partial class ServerListPageView : ServerViewBase
    {
        private Point? _dragStartPoint = null;

        public ServerListPageView()
        {
            InitializeComponent();
            MouseMove += (sender, args) =>
            {
                var p = args.GetPosition(GridBottom);
                GridBottom.Visibility = p.Y > 0 ? Visibility.Collapsed : Visibility.Visible;
            };

            Loaded += (sender, args) =>
            {
                _checkBoxSelectedAll = CheckBoxSelectedAll;
                _lvServerCards = LvServerCards;
            };
        }

        private void ServerListItemSource_OnFilter(object sender, FilterEventArgs e)
        {
            if (e.Item is ProtocolBaseViewModel server
                && DataContext is ServerPageViewModelBase vm)
            {
                var activeProto = IoC.TryGet<MainWindowViewModel>()?.SelectedProtocolTab;
                var protoMatch = string.IsNullOrEmpty(activeProto)
                    || string.Equals(activeProto, "ALL", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(activeProto, "SSH", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(server.Server.Protocol, activeProto, StringComparison.OrdinalIgnoreCase);
                if (protoMatch && (vm.IsServerVisible.TryGetValue(server, out var flag) == false || flag))
                {
                    e.Accepted = true;
                }
                else
                {
                    e.Accepted = false;
                    server.IsSelected = false;
                }
                server.SetIsVisible(e.Accepted);

                if (IoC.Get<DataSourceService>().AdditionalSources.Any())
                {
                    RefreshHeaderCheckBox();
                }
            }
        }

        private void ItemsCheckBox_OnClick(object sender, RoutedEventArgs e)
        {
            ItemsCheckBox_OnClick_Static(sender, e);
        }

        private static CheckBox? _checkBoxSelectedAll;
        private static ListBox? _lvServerCards;
        public static void ItemsCheckBox_OnClick_Static(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not CheckBox checkBox) return;
            if (_checkBoxSelectedAll == null) return;
            if (_lvServerCards == null) return;

            if (checkBox == _checkBoxSelectedAll)
            {
                var expanderList = Visuals.FindVisualChilds<Expander>(_lvServerCards);
                foreach (var expander in expanderList)
                {
                    if (expander.FindName("HeaderCheckBox") is CheckBox headerCheckBox)
                    {
                        headerCheckBox.IsChecked = checkBox.IsChecked == true;
                    }
                }
            }
            if (checkBox.Name == "HeaderCheckBox")
            {
                var group = (CollectionViewGroup)checkBox.DataContext;
                foreach (var obj in group.Items)
                {
                    if (obj is ProtocolBaseViewModel item)
                        item.IsSelected = checkBox.IsChecked == true;
                }
            }
            else
            {
                var expander = Visuals.VisualUpwardSearch<Expander>(checkBox);
                RefreshCheckExpanderHeaderCheckBoxState(expander);
            }
        }

        private static void RefreshCheckExpanderHeaderCheckBoxState(Expander? expander)
        {
            if (expander?.FindName("HeaderCheckBox") is CheckBox headerCheckBox)
            {
                var group = (CollectionViewGroup)expander.DataContext;
                if (group.Items.OfType<ProtocolBaseViewModel>().Any(x => x.IsSelected))
                {
                    if (group.Items.OfType<ProtocolBaseViewModel>().All(x => x.IsSelected))
                        headerCheckBox.IsChecked = true;
                    else
                        headerCheckBox.IsChecked = null;
                }
                else
                {
                    headerCheckBox.IsChecked = false;
                }
            }
        }

        private readonly UiDebounce _debounceDispatcher = new();
        public void RefreshHeaderCheckBox()
        {
            if (_lvServerCards == null) return;
            Execute.OnUIThreadSync(() =>
            {
                _debounceDispatcher.Debounce(200, (obj) =>
                {
                    if (_lvServerCards != null)
                    {
                        var expanderList = Visuals.FindVisualChilds<Expander>(_lvServerCards);
                        foreach (var expander in expanderList)
                        {
                            RefreshCheckExpanderHeaderCheckBoxState(expander);
                        }
                    }
                });
            });
        }

        private ProtocolBaseViewModel? _shiftSelectStartItem = null;
        private void ServerList_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            _dragStartPoint = e.GetPosition(this);

            if (e.ClickCount == 1 && sender is DependencyObject obj)
            {
                if (Visuals.VisualUpwardSearch<ListBoxItem>(obj) is { DataContext: ProtocolBaseViewModel vm })
                {
                    if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
                    {
                        vm.IsSelected = !vm.IsSelected;
                    }
                    else if (Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift))
                    {
                        if (_shiftSelectStartItem != null)
                        {
                            var items = LvServerCards.Items.Cast<ProtocolBaseViewModel>().ToList();
                            int startIdx = items.IndexOf(_shiftSelectStartItem);
                            int endIdx = items.IndexOf(vm);
                            if (startIdx < 0 || endIdx < 0)
                            {
                                _shiftSelectStartItem = null;
                            }
                            if (startIdx > endIdx)
                                (startIdx, endIdx) = (endIdx, startIdx);
                            for (int i = 0; i < items.Count; i++)
                            {
                                items[i].IsSelected = (i >= startIdx && i <= endIdx);
                            }
                            e.Handled = true;
                        }
                    }
                    else
                    {
                        _shiftSelectStartItem = vm;
                    }
                }
            }
        }

        private void ServerListExpanderIcon_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is DependencyObject obj)
            {
                if (Visuals.VisualUpwardSearch<GroupItem>(obj) != null)
                {
                    e.Handled = true;
                }
            }
        }

        private void ServerList_PreviewMouseMoveEvent(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _dragStartPoint = null;
                return;
            }

            // Do not hijack button/checkbox clicks or tiny sub-threshold jitter before double-click!
            if (e.OriginalSource is DependencyObject origSource)
            {
                if (Visuals.VisualUpwardSearch<ButtonBase>(origSource) != null)
                    return;
            }

            if (_dragStartPoint.HasValue)
            {
                var cur = e.GetPosition(this);
                if (Math.Abs(cur.X - _dragStartPoint.Value.X) < 6.0 && Math.Abs(cur.Y - _dragStartPoint.Value.Y) < 6.0)
                    return;
            }

            try
            {
                if (sender is ListBoxItem { DataContext: ProtocolBaseViewModel protocol } listBoxItem
                    && LocalityListViewService.Settings.ServerOrderBy == EnumServerOrderBy.Custom
                    && protocol.HoverNoteDisplayControl?.PopupNoteContent.Content == null)
                {
                    _dragStartPoint = null;
                    var dataObj = new DataObject();
                    dataObj.SetData("DragSource", listBoxItem);
                    DragDrop.DoDragDrop(listBoxItem, dataObj, DragDropEffects.Move);
                    listBoxItem.IsSelected = true;
                }
                else if (sender is DependencyObject obj)
                {
                    if (e.OriginalSource is DependencyObject os
                        && Visuals.VisualUpwardSearch<NoteDisplayAndEditor>(os) != null)
                    {
                        return;
                    }
                    GroupItem? groupItem = sender as GroupItem ?? Visuals.VisualUpwardSearch<GroupItem>(obj);
                    if (groupItem != null)
                    {
                        _dragStartPoint = null;
                        var dataObj = new DataObject();
                        dataObj.SetData("DragSource", groupItem);
                        DragDrop.DoDragDrop(groupItem, dataObj, DragDropEffects.Move);
                    }
                }
            }
            catch (Exception ex)
            {
                UnifyTracing.Error(ex);
            }
        }

        private void ServerList_OnDrop(object sender, DragEventArgs e)
        {
            try
            {
                if (e.OriginalSource is DependencyObject os
                    && Visuals.VisualUpwardSearch<NoteDisplayAndEditor>(os) != null)
                {
                    return;
                }

                if (LocalityListViewService.Settings.ServerOrderBy == EnumServerOrderBy.Custom
                    && e.Data.GetData("DragSource") is ListBoxItem { DataContext: ProtocolBaseViewModel toBeMovedProtocol }
                    && sender is ListBoxItem { DataContext: ProtocolBaseViewModel target } targetListBoxItem
                    && toBeMovedProtocol != target)
                {
                    var pageVm = IoC.Get<ServerListPageViewModel>();
                    var items = LvServerCards.Items.Cast<ProtocolBaseViewModel>()
                        .Where(x => x is not ProtocolBaseViewModelDummy)
                        .ToList();
                    int removedIdx = items.IndexOf(toBeMovedProtocol);
                    int targetIdx = items.IndexOf(target);
                    bool isNextDoor = Math.Abs(removedIdx - targetIdx) == 1;

                    int append = 0;
                    if (isNextDoor && removedIdx < targetIdx)
                    {
                        append = 1;
                    }
                    else if (!isNextDoor)
                    {
                        // 2D Card Grid uses horizontal X split; 1D List uses vertical Y split
                        var pos = e.GetPosition(targetListBoxItem);
                        bool afterHalf = pageVm.CurrentViewInListPage == EnumServerViewStatus.Card
                            ? pos.X > targetListBoxItem.ActualWidth / 2.0
                            : pos.Y > targetListBoxItem.ActualHeight / 2.0;
                        if (afterHalf) append = 1;
                    }

                    if (removedIdx >= 0 && targetIdx >= 0 && removedIdx != targetIdx)
                    {
                        items.RemoveAt(removedIdx);
                        targetIdx = items.IndexOf(target) + append;
                        if (targetIdx >= items.Count)
                            items.Add(toBeMovedProtocol);
                        else
                            items.Insert(Math.Max(0, targetIdx), toBeMovedProtocol);

                        pageVm.CommitCustomOrder(items);
                    }
                }
            }
            catch (Exception ex)
            {
                UnifyTracing.Error(ex);
            }
        }

        private void TagList_PreviewMouseMoveEvent(object sender, MouseEventArgs e)
        {
            ServerPageView_TagListHelper.TagList_PreviewMouseMoveEvent(sender, e);
        }

        private void TagList_OnDrop(object sender, DragEventArgs e)
        {
            ServerPageView_TagListHelper.TagList_OnDrop(DataContext, sender, e);
        }

        private void HeaderTag_OnClick(object sender, RoutedEventArgs e)
        {
            ServerPageView_TagListHelper.HeaderTag_OnClick(DataContext, sender, e);
        }

        private void ServerName_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is Grid && DataContext is ServerListPageViewModel vm)
            {
                vm.NameWidth = e.NewSize.Width;
            }
        }

        private void ServerNote_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is Grid && DataContext is ServerListPageViewModel vm)
            {
                vm.NoteWidth = e.NewSize.Width;
            }
        }
    }

    public class NameMaxWidthConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double windowWidth = IoC.Get<MainWindowView>().Width;
            double free = windowWidth - 200.0 - (double)value - 20.0;
            return Math.Max(80.0, free);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }

    public class NoteMaxWidthConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double windowWidth = IoC.Get<MainWindowView>().Width;
            double free = windowWidth - 200.0 - (double)value - 20.0;
            return Math.Max(80.0, free);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }

    public class ConverterTagNameCount : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values.Length == 3 && values[0] is string tagName && values[1] is int count && values[2] is bool isPinned)
            {
                return isPinned ? $"📌 {tagName} ({count})" : $"{tagName} ({count})";
            }
            return values[0];
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotImplementedException();
    }
}
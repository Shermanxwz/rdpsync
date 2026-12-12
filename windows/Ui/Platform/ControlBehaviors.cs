// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;

namespace RdpSync.Platform;

public static class ExternalLinks
{
    public static readonly DependencyProperty IsOpenExternalProperty = DependencyProperty.RegisterAttached(
        "IsOpenExternal", typeof(bool), typeof(ExternalLinks), new PropertyMetadata(false, (target, change) =>
        {
            if (target is not Hyperlink link) return;
            link.RequestNavigate -= Follow;
            if (change.NewValue is true) link.RequestNavigate += Follow;
        }));

    public static bool GetIsOpenExternal(DependencyObject target) => (bool)target.GetValue(IsOpenExternalProperty);
    public static void SetIsOpenExternal(DependencyObject target, bool value) => target.SetValue(IsOpenExternalProperty, value);
    private static void Follow(object sender, RequestNavigateEventArgs args)
    {
        args.Handled = true;
        OpenUriBySystem(args.Uri.ToString());
    }

    internal static bool Allowed(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var url) &&
        url.Scheme is "http" or "https" && !string.IsNullOrWhiteSpace(url.Host) &&
        string.IsNullOrEmpty(url.UserInfo) && !url.IsUnc;

    public static void OpenUriBySystem(string text)
    {
        if (!Allowed(text)) return;
        BestEffort.TryCatch(() => Process.Start(new ProcessStartInfo(new Uri(text).AbsoluteUri)
        {
            UseShellExecute = true
        })?.Dispose());
    }
}

public static class HorizontalWheel
{
    public static readonly DependencyProperty IsHorizontalScrollOnWheelEnabledProperty = DependencyProperty.RegisterAttached(
        "IsHorizontalScrollOnWheelEnabled", typeof(bool), typeof(HorizontalWheel), new PropertyMetadata(false, (obj, change) =>
        {
            if (obj is not UIElement element) return;
            element.PreviewMouseWheel -= Scroll;
            if (change.NewValue is true) element.PreviewMouseWheel += Scroll;
        }));
    public static bool GetIsHorizontalScrollOnWheelEnabled(DependencyObject o) => (bool)o.GetValue(IsHorizontalScrollOnWheelEnabledProperty);
    public static void SetIsHorizontalScrollOnWheelEnabled(DependencyObject o, bool value) => o.SetValue(IsHorizontalScrollOnWheelEnabledProperty, value);
    private static void Scroll(object sender, MouseWheelEventArgs e)
    {
        var scroller = sender as ScrollViewer ?? Visuals.FindVisualChild<ScrollViewer>((DependencyObject)sender);
        if (scroller == null || scroller.ScrollableWidth <= 0) return;
        double next = Math.Clamp(scroller.HorizontalOffset - e.Delta * 0.5, 0, scroller.ScrollableWidth);
        if (next == scroller.HorizontalOffset) return;
        scroller.ScrollToHorizontalOffset(next);
        e.Handled = true;
    }
}

public static class MiddleButton
{
    public static readonly DependencyProperty MouseMiddleDownProperty = DependencyProperty.RegisterAttached(
        "MouseMiddleDown", typeof(ICommand), typeof(MiddleButton), new PropertyMetadata(null, (obj, change) =>
        {
            if (obj is not UIElement control) return;
            control.PreviewMouseDown -= Click;
            if (change.NewValue is ICommand) control.PreviewMouseDown += Click;
        }));
    public static readonly DependencyProperty MouseMiddleDownParameterProperty = DependencyProperty.RegisterAttached(
        "MouseMiddleDownParameter", typeof(object), typeof(MiddleButton));
    public static ICommand? GetMouseMiddleDown(DependencyObject o) => (ICommand?)o.GetValue(MouseMiddleDownProperty);
    public static void SetMouseMiddleDown(DependencyObject o, ICommand? value) => o.SetValue(MouseMiddleDownProperty, value);
    public static object? GetMouseMiddleDownParameter(DependencyObject o) => o.GetValue(MouseMiddleDownParameterProperty);
    public static void SetMouseMiddleDownParameter(DependencyObject o, object? value) => o.SetValue(MouseMiddleDownParameterProperty, value);
    private static void Click(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Middle || sender is not DependencyObject target) return;
        var command = GetMouseMiddleDown(target);
        var parameter = GetMouseMiddleDownParameter(target);
        if (command?.CanExecute(parameter) != true) return;
        args.Handled = true;
        command.Execute(parameter);
    }
}

public static class FocusRequest
{
    public static readonly DependencyProperty IsFocusedProperty = DependencyProperty.RegisterAttached(
        "IsFocused", typeof(bool), typeof(FocusRequest),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnRequest));

    public static bool GetIsFocused(DependencyObject obj) => (bool)obj.GetValue(IsFocusedProperty);
    public static void SetIsFocused(DependencyObject obj, bool value) => obj.SetValue(IsFocusedProperty, value);

    private static void OnRequest(DependencyObject obj, DependencyPropertyChangedEventArgs args)
    {
        if (obj is not UIElement control) return;
        control.IsKeyboardFocusedChanged -= OnFocusChanged;
        control.IsKeyboardFocusedChanged += OnFocusChanged;
        if (args.NewValue is true && !control.IsKeyboardFocused)
            control.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (GetIsFocused(control) && control.IsVisible) control.Focus();
            }));
    }
    private static void OnFocusChanged(object sender, DependencyPropertyChangedEventArgs args) =>
        ((UIElement)sender).SetCurrentValue(IsFocusedProperty, args.NewValue);
}

public static class TextSelection
{
    public static readonly DependencyProperty CaretIndexProperty = DependencyProperty.RegisterAttached(
        "CaretIndex", typeof(int), typeof(TextSelection),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (obj, change) =>
        {
            if (obj is not TextBox box) return;
            box.SelectionChanged -= Track;
            if ((int)change.NewValue >= 0 && box.CaretIndex != (int)change.NewValue)
                box.CaretIndex = Math.Min(box.Text.Length, (int)change.NewValue);
            box.SelectionChanged += Track;
        }));

    public static int GetCaretIndex(DependencyObject obj) => (int)obj.GetValue(CaretIndexProperty);
    public static void SetCaretIndex(DependencyObject obj, int value) => obj.SetValue(CaretIndexProperty, value);
    private static void Track(object sender, RoutedEventArgs args)
    {
        var box = (TextBox)sender;
        box.SetCurrentValue(CaretIndexProperty, box.CaretIndex);
    }
}

public sealed class ColorSwatch : Button
{
    public static readonly DependencyProperty HexColorProperty = DependencyProperty.Register(
        nameof(HexColor), typeof(string), typeof(ColorSwatch),
        new FrameworkPropertyMetadata("#00000000", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, Changed));
    public static readonly DependencyProperty HexVisibleProperty = DependencyProperty.Register(
        nameof(HexVisible), typeof(Visibility), typeof(ColorSwatch), new PropertyMetadata(Visibility.Visible, Changed));
    public string HexColor { get => (string)GetValue(HexColorProperty); set => SetValue(HexColorProperty, value); }
    public Visibility HexVisible { get => (Visibility)GetValue(HexVisibleProperty); set => SetValue(HexVisibleProperty, value); }
    public ColorSwatch()
    {
        MinWidth = 32;
        MinHeight = 24;
        UpdateColor();
    }

    private static void Changed(DependencyObject obj, DependencyPropertyChangedEventArgs args) => ((ColorSwatch)obj).UpdateColor();
    private void UpdateColor()
    {
        Background = ColorPalette.ColorToMediaBrush(HexColor);
        ToolTip = HexColor;
        Content = HexVisible == Visibility.Visible ? HexColor : "";
        System.Windows.Automation.AutomationProperties.SetName(this, "Color " + HexColor);
    }

    protected override void OnClick()
    {
        base.OnClick();
        var color = ColorPalette.HexColorToMediaColor(HexColor);
        using var picker = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true, Color = System.Drawing.Color.FromArgb(color.R, color.G, color.B)
        };
        if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            SetCurrentValue(HexColorProperty, $"#FF{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}");
    }
}

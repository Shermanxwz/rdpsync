// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using System.Windows.Media;

namespace RdpSync.Platform;

/// <summary>Per-control visual state values for the shared button templates.</summary>
public static class Interaction
{
    public static readonly DependencyProperty OpacityProperty = DependencyProperty.RegisterAttached(
        "Opacity", typeof(double), typeof(Interaction), new PropertyMetadata(1d));
    public static double GetOpacity(DependencyObject item) => (double)item.GetValue(OpacityProperty);
    public static void SetOpacity(DependencyObject item, double value) => item.SetValue(OpacityProperty, value);

    public static readonly DependencyProperty OpacityAccentProperty = DependencyProperty.RegisterAttached(
        "OpacityAccent", typeof(double), typeof(Interaction), new PropertyMetadata(1d));
    public static double GetOpacityAccent(DependencyObject item) => (double)item.GetValue(OpacityAccentProperty);
    public static void SetOpacityAccent(DependencyObject item, double value) => item.SetValue(OpacityAccentProperty, value);

    public static readonly DependencyProperty OpacityOnMouseDownProperty = DependencyProperty.RegisterAttached(
        "OpacityOnMouseDown", typeof(double), typeof(Interaction), new PropertyMetadata(1d));
    public static double GetOpacityOnMouseDown(DependencyObject item) => (double)item.GetValue(OpacityOnMouseDownProperty);
    public static void SetOpacityOnMouseDown(DependencyObject item, double value) => item.SetValue(OpacityOnMouseDownProperty, value);

    public static readonly DependencyProperty BorderOpacityProperty = DependencyProperty.RegisterAttached(
        "BorderOpacity", typeof(double), typeof(Interaction), new PropertyMetadata(1d));
    public static double GetBorderOpacity(DependencyObject item) => (double)item.GetValue(BorderOpacityProperty);
    public static void SetBorderOpacity(DependencyObject item, double value) => item.SetValue(BorderOpacityProperty, value);

    public static readonly DependencyProperty BorderOpacityOnMouseDownProperty = DependencyProperty.RegisterAttached(
        "BorderOpacityOnMouseDown", typeof(double), typeof(Interaction), new PropertyMetadata(1d));
    public static double GetBorderOpacityOnMouseDown(DependencyObject item) => (double)item.GetValue(BorderOpacityOnMouseDownProperty);
    public static void SetBorderOpacityOnMouseDown(DependencyObject item, double value) => item.SetValue(BorderOpacityOnMouseDownProperty, value);

    public static readonly DependencyProperty BorderCornerRadiusProperty = DependencyProperty.RegisterAttached(
        "BorderCornerRadius", typeof(CornerRadius), typeof(Interaction), new PropertyMetadata(new CornerRadius(5)));
    public static CornerRadius GetBorderCornerRadius(DependencyObject item) => (CornerRadius)item.GetValue(BorderCornerRadiusProperty);
    public static void SetBorderCornerRadius(DependencyObject item, CornerRadius value) => item.SetValue(BorderCornerRadiusProperty, value);

    public static readonly DependencyProperty BackgroundAccentProperty = DependencyProperty.RegisterAttached(
        "BackgroundAccent", typeof(Brush), typeof(Interaction), new PropertyMetadata(Brushes.Transparent));
    public static Brush GetBackgroundAccent(DependencyObject item) => (Brush)item.GetValue(BackgroundAccentProperty);
    public static void SetBackgroundAccent(DependencyObject item, Brush value) => item.SetValue(BackgroundAccentProperty, value);

    public static readonly DependencyProperty BackgroundOnMouseDownProperty = DependencyProperty.RegisterAttached(
        "BackgroundOnMouseDown", typeof(Brush), typeof(Interaction), new PropertyMetadata(Brushes.Transparent));
    public static Brush GetBackgroundOnMouseDown(DependencyObject item) => (Brush)item.GetValue(BackgroundOnMouseDownProperty);
    public static void SetBackgroundOnMouseDown(DependencyObject item, Brush value) => item.SetValue(BackgroundOnMouseDownProperty, value);

    public static readonly DependencyProperty ForegroundAccentProperty = DependencyProperty.RegisterAttached(
        "ForegroundAccent", typeof(Brush), typeof(Interaction), new PropertyMetadata(Brushes.Transparent));
    public static Brush GetForegroundAccent(DependencyObject item) => (Brush)item.GetValue(ForegroundAccentProperty);
    public static void SetForegroundAccent(DependencyObject item, Brush value) => item.SetValue(ForegroundAccentProperty, value);

    public static readonly DependencyProperty ForegroundOnMouseDownProperty = DependencyProperty.RegisterAttached(
        "ForegroundOnMouseDown", typeof(Brush), typeof(Interaction), new PropertyMetadata(Brushes.Transparent));
    public static Brush GetForegroundOnMouseDown(DependencyObject item) => (Brush)item.GetValue(ForegroundOnMouseDownProperty);
    public static void SetForegroundOnMouseDown(DependencyObject item, Brush value) => item.SetValue(ForegroundOnMouseDownProperty, value);

    public static readonly DependencyProperty BorderBrushOnMouseOverProperty = DependencyProperty.RegisterAttached(
        "BorderBrushOnMouseOver", typeof(Brush), typeof(Interaction), new PropertyMetadata(Brushes.Transparent));
    public static Brush GetBorderBrushOnMouseOver(DependencyObject item) => (Brush)item.GetValue(BorderBrushOnMouseOverProperty);
    public static void SetBorderBrushOnMouseOver(DependencyObject item, Brush value) => item.SetValue(BorderBrushOnMouseOverProperty, value);

    public static readonly DependencyProperty BorderBrushOnMouseDownProperty = DependencyProperty.RegisterAttached(
        "BorderBrushOnMouseDown", typeof(Brush), typeof(Interaction), new PropertyMetadata(Brushes.Transparent));
    public static Brush GetBorderBrushOnMouseDown(DependencyObject item) => (Brush)item.GetValue(BorderBrushOnMouseDownProperty);
    public static void SetBorderBrushOnMouseDown(DependencyObject item, Brush value) => item.SetValue(BorderBrushOnMouseDownProperty, value);
}

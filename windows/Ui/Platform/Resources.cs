// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Xml;
using System.Xml.Linq;

namespace RdpSync.Platform;

internal static class AppResources
{
    public static Uri GetUriFromCurrentAssembly(string path) => new(GetUriPathFromCurrentAssembly(path));
    public static string GetUriPathFromCurrentAssembly(string path) =>
        "pack://application:,,,/" + typeof(AppResources).Assembly.GetName().Name + ";component/" + path.TrimStart('/');
}

internal static class TranslationFiles
{
    internal static ResourceDictionary LangDictFromXamlUri(Uri path) =>
        (ResourceDictionary)Application.LoadComponent(new Uri(path.AbsolutePath, UriKind.Relative));

    // A user-provided translation file is data. Never instantiate arbitrary XAML objects.
    internal static ResourceDictionary LangDictFromXamlFile(string path)
    {
        using var input = File.OpenRead(path);
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            XmlResolver = null, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 2_000_000
        });
        var root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
        if (root?.Name.LocalName != "ResourceDictionary") throw new InvalidDataException();
        var result = new ResourceDictionary();
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var node in root.Elements())
        {
            if (node.Name.LocalName != "String" || node.HasElements ||
                node.Attribute(x + "Key")?.Value is not string key || string.IsNullOrWhiteSpace(key))
                throw new InvalidDataException("Only named text values are allowed in a language file.");
            result.Add(key, node.Value);
        }
        return result;
    }

    internal static List<string> FindMissingFields(ResourceDictionary reference, ResourceDictionary selected) =>
        reference.Keys.OfType<string>().Where(key => !selected.Contains(key)).ToList();
}

internal static class Visuals
{
    public static T? VisualUpwardSearch<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) :
                node is FrameworkContentElement content ? content.Parent : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    public static IEnumerable<T> FindVisualChilds<T>(DependencyObject? node) where T : DependencyObject
    {
        if (node is not (Visual or Visual3D)) yield break;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
        {
            var child = VisualTreeHelper.GetChild(node, index);
            if (child is T hit) yield return hit;
            foreach (var item in FindVisualChilds<T>(child)) yield return item;
        }
    }

    public static T? FindVisualChild<T>(DependencyObject? node) where T : DependencyObject =>
        FindVisualChilds<T>(node).FirstOrDefault();

    public static object? GetItemOnPosition(UIElement control, Point point) =>
        VisualUpwardSearch<System.Windows.Controls.ListViewItem>(control.InputHitTest(point) as DependencyObject)?.DataContext;

    public static FrameworkElement? FindElementByName(this DependencyObject parent, string name) =>
        FindVisualChilds<FrameworkElement>(parent).FirstOrDefault(child => child.Name == name);

    private static void Slide(Storyboard story, double seconds, double initial, double final)
    {
        var animation = new DoubleAnimation(initial, final, TimeSpan.FromSeconds(seconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTargetProperty(animation, new PropertyPath("(0).(1)",
            UIElement.RenderTransformProperty, TranslateTransform.XProperty));
        story.Children.Add(animation);
    }

    public static void AddSlideFromLeft(this Storyboard story, double seconds, double width) => Slide(story, seconds, -width, 0);
    public static void AddSlideFromRight(this Storyboard story, double seconds, double width) => Slide(story, seconds, width, 0);
    public static void AddSlideToLeft(this Storyboard story, double seconds, double width) => Slide(story, seconds, 0, -width);
    public static void AddSlideToRight(this Storyboard story, double seconds, double width) => Slide(story, seconds, 0, width);

    public static void AddFadeIn(this Storyboard story, double seconds)
    {
        var opacity = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(seconds));
        Storyboard.SetTargetProperty(opacity, new PropertyPath(UIElement.OpacityProperty));
        story.Children.Add(opacity);
    }

    public static void AddFadeOut(this Storyboard story, double seconds)
    {
        var opacity = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(seconds));
        Storyboard.SetTargetProperty(opacity, new PropertyPath(UIElement.OpacityProperty));
        story.Children.Add(opacity);
    }
}

internal static class ColorPalette
{
    public static Color HexColorToMediaColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length > 32) return Colors.Transparent;
        try
        {
            if (hex.Length is 6 or 8 && hex.All(Uri.IsHexDigit)) hex = "#" + hex;
            return (Color)ColorConverter.ConvertFromString(hex)!;
        }
        catch (FormatException) { return Colors.Transparent; }
        catch (NotSupportedException) { return Colors.Transparent; }
    }

    public static SolidColorBrush ColorToMediaBrush(string? hex)
    {
        var brush = new SolidColorBrush(HexColorToMediaColor(hex));
        brush.Freeze();
        return brush;
    }

    public static bool ColorIsTransparent(string? hex) => HexColorToMediaColor(hex).A == 0;
}

public sealed class HexBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        ColorPalette.ColorToMediaBrush(value as string);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is SolidColorBrush brush ? brush.Color.ToString() : Binding.DoNothing;
}

public enum ComparisonMode { Visible, Collapsed, Equal, Invert, Transparent, TrueVisible, FalseVisible }

public sealed class ConditionConverter : IValueConverter
{
    public ComparisonMode Mode { get; set; }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool same = Equals(value, parameter) || value != null && parameter is string text && value.ToString() == text;
        static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
        return Mode switch
        {
            ComparisonMode.Equal => same,
            ComparisonMode.Invert => value is not true,
            ComparisonMode.Transparent => ColorPalette.ColorIsTransparent(value as string),
            ComparisonMode.TrueVisible => Show(value is true),
            ComparisonMode.FalseVisible => Show(value is not true),
            ComparisonMode.Collapsed => Show(!same),
            _ => Show(same)
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Mode == ComparisonMode.Invert && value is bool flag ? !flag : Binding.DoNothing;
}

public sealed class EqualValues : IMultiValueConverter
{
    public object Convert(object[] values, Type type, object parameter, CultureInfo culture) =>
        values.Length > 1 && values.Skip(1).All(value => Equals(value, values[0]));
    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) =>
        types.Select(_ => Binding.DoNothing).ToArray();
}

public sealed class FitText : IMultiValueConverter
{
    public object Convert(object[] values, Type type, object parameter, CultureInfo culture)
    {
        if (values.Length < 5 || values[0] is not string text || values[1] is not double width ||
            values[2] is not FontFamily family || values[3] is not FontStyle style ||
            values[4] is not FontWeight weight || !double.IsFinite(width)) return 14.0;
        var face = new Typeface(family, style, weight, FontStretches.Normal);
        var sample = new FormattedText(text, culture, FlowDirection.LeftToRight, face, 14, Brushes.Black, 1);
        return Math.Clamp(14 * width / Math.Max(1, sample.Width), 9, 18);
    }
    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) =>
        types.Select(_ => Binding.DoNothing).ToArray();
}

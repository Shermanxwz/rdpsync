// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace _1RM.View.Host.ProtocolHosts;

/// <summary>Shared accessible glyph buttons for the right edge of remote session canvases.</summary>
internal static class SessionToolbar
{
    internal static Button MakeToolBtn(string glyph, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = glyph,
            ToolTip = tooltip,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            Width = 34,
            Height = 32,
            Margin = new Thickness(0, 2, 0, 2),
            FontSize = 14,
            Background = Brushes.Transparent,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E2E8F0")),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bdFactory = new FrameworkElementFactory(typeof(Border));
        bdFactory.Name = "Bd";
        bdFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bdFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        var cpFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        cpFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cpFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bdFactory.AppendChild(cpFactory);
        tpl.VisualTree = bdFactory;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush((Color)ColorConverter.ConvertFromString("#263447")), "Bd"));
        tpl.Triggers.Add(hover);
        btn.Template = tpl;
        System.Windows.Automation.AutomationProperties.SetName(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    internal static Border MakeToolDivider() => new()
    {
        Height = 1,
        Width = 22,
        Margin = new Thickness(0, 4, 0, 4),
        Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2B384A")),
    };
}

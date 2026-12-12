using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Shape = Avalonia.Controls.Shapes.Path;

namespace UTvTU.Next;

internal static class LaunchControls {
    internal static Shape Glyph(string data, double width, double height, string color = "#000000") => new() {
        Data = Geometry.Parse(data), Fill = Brush.Parse(color), Stretch = Stretch.None,
        Width = width, Height = height, RenderTransformOrigin = RelativePoint.TopLeft
    };

    internal static Button ActionButton(ControlTheme theme, string label, Control content, double w, double h, Action click, int radius = 10, bool plain = false) {
        var button = new Button {
            Theme = theme, Content = content,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Width = w, Height = h, Margin = default, Padding = default, MinWidth = 0, MinHeight = 0,
            Background = plain ? Brushes.Transparent : Brush.Parse("#E7E7E7"), Foreground = Brushes.Black,
            BorderThickness = default, CornerRadius = new CornerRadius(radius)
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    internal static TextBlock Label(string text, double size, FontWeight weight = FontWeight.Normal) =>
        new() { Text = text, FontSize = size, FontWeight = weight, Foreground = Brushes.Black,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

}

using System;
using Avalonia;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Shape = Avalonia.Controls.Shapes.Path;

namespace UTvTU.Next;

internal static class LaunchControls {
    internal static Shape Glyph(string data, double width, double height, string ink = "Next.Ink") => new() {
        Data = Geometry.Parse(data), [!Shape.FillProperty] = new DynamicResourceExtension(ink), Stretch = Stretch.None,
        Width = width, Height = height, RenderTransformOrigin = RelativePoint.TopLeft
    };

    internal static Button ActionButton(ControlTheme theme, string label, Control content, double w, double h, Action click, int radius = 5, bool plain = false) {
        var button = new Button {
            Theme = theme, Content = content,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Width = w, Height = h, Margin = default, Padding = default, MinWidth = 0, MinHeight = 0,
            Background = Brushes.Transparent,
            [!Button.ForegroundProperty] = new DynamicResourceExtension("Next.Ink"),
            BorderThickness = new Thickness(plain ? 0 : 1), CornerRadius = new CornerRadius(radius)
        };
        if (!plain) {
            button.Classes.Add("raised");
            button[!Button.BackgroundProperty] = new DynamicResourceExtension("Next.Face");
            button[!Button.BorderBrushProperty] = new DynamicResourceExtension("Next.Edge");
        }
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    internal static TextBlock Label(string text, double size, FontWeight weight = FontWeight.Normal, string ink = "Next.Ink") =>
        new() { Text = text, FontSize = size, FontWeight = weight, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(ink),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

}

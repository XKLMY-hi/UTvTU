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

    internal static Button ActionButton(ControlTheme theme, string label, Control content, double w, double h, Action click, int radius = 10, bool plain = false, bool primary = false) {
        var button = new Button {
            Theme = theme, Content = content,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Width = w, Height = h, Margin = default, Padding = default, MinWidth = 0, MinHeight = 0,
            Background = Brushes.Transparent,
            [!Button.ForegroundProperty] = new DynamicResourceExtension(primary ? "Next.OnPrimary" : "Next.Ink"),
            BorderThickness = default, CornerRadius = new CornerRadius(radius)
        };
        if (!plain) {
            if (primary) button.Classes.Add("primary");
            button[!Button.BackgroundProperty] = new DynamicResourceExtension(primary ? "Next.Primary" : "Next.Soft");
        }
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    internal static TextBlock Label(string text, double size, FontWeight weight = FontWeight.Normal, string ink = "Next.Ink") =>
        new() { Text = text, FontSize = size, FontWeight = weight, [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(ink),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

}

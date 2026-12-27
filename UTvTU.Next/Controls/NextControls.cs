using System;
using Avalonia;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using UTvTU.Next.Theming;
using Shape = Avalonia.Controls.Shapes.Path;

namespace UTvTU.Next.Controls;

internal enum ButtonKind { Standard, Primary, Plain, Album }

internal static class NextControls {
    internal static Shape Glyph(string data, double width, double height, string ink = "Next.Ink") => new() {
        Data = Geometry.Parse(data), [!Shape.FillProperty] = new DynamicResourceExtension(ink), Stretch = Stretch.None,
        Width = width, Height = height, RenderTransformOrigin = RelativePoint.TopLeft
    };

    internal static Button ActionButton(string label, Control content, double w, double h, Action click, int radius = 10, ButtonKind kind = ButtonKind.Standard) {
        bool primary = kind == ButtonKind.Primary;
        var button = new Button {
            [!Button.ThemeProperty] = new DynamicResourceExtension(kind == ButtonKind.Album ? "Next.AlbumTheme" : "Next.ActionTheme"),
            Content = content,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Width = w, Height = h, Margin = default, Padding = default, MinWidth = 0, MinHeight = 0,
            Background = Brushes.Transparent,
            [!Button.ForegroundProperty] = new DynamicResourceExtension(NextPalette.Key(primary ? NextColor.OnPrimary : NextColor.Ink)),
            BorderThickness = default, CornerRadius = new CornerRadius(radius)
        };
        if (kind is ButtonKind.Standard or ButtonKind.Primary) {
            if (primary) button.Classes.Add("primary");
            button[!Button.BackgroundProperty] = new DynamicResourceExtension(NextPalette.Key(primary ? NextColor.Primary : NextColor.Soft));
        }
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }

    internal static TextBlock Label(string text, double size, FontWeight weight = FontWeight.Normal, string ink = "Next.Ink", IBrush? fixedInk = null) {
        var label = new TextBlock { Text = text, FontSize = size, FontWeight = weight,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (fixedInk != null) label.Foreground = fixedInk;
        else label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(ink);
        return label;
    }

}

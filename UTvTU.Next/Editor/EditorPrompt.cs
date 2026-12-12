using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using UTvTU.Next.Controls;
using static UTvTU.Next.Controls.NextControls;

namespace UTvTU.Next.Editor;

public enum Decision { Cancel, Yes, No }
public enum PromptKind { Notice, Confirm, SaveChanges }

public static class EditorPrompt {
    public static Task<Decision> Show(Window owner, Func<string, string> text, string title, string message, PromptKind kind) {
        var window = new Window {
            Title = title, Icon = owner.Icon, FontFamily = owner.FontFamily,
            Width = 480, CanResize = false, SizeToContent = SizeToContent.Height,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            [!Window.BackgroundProperty] = new DynamicResourceExtension("Next.Surface")
        };
        var body = new StackPanel { Margin = new Thickness(24), Spacing = 24 };
        var label = Label(message, 14);
        label.TextWrapping = TextWrapping.Wrap;
        label.TextTrimming = TextTrimming.None;
        body.Children.Add(new ScrollViewer { Content = label, MaxHeight = 320,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right };
        void Add(string key, Decision answer, bool primary = false) {
            string value = text(key);
            actions.Children.Add(ActionButton(value, Label(value, 13, FontWeight.SemiBold, primary ? "Next.OnPrimary" : "Next.Ink"),
                112, 38, () => window.Close(answer), kind: primary ? ButtonKind.Primary : ButtonKind.Standard));
        }
        if (kind == PromptKind.SaveChanges) Add("button.cancel", Decision.Cancel);
        if (kind != PromptKind.Notice) Add("button.no", Decision.No);
        Add(kind == PromptKind.Notice ? "button.ok" : "button.yes", Decision.Yes, true);
        body.Children.Add(actions);
        window.Content = body;
        window.KeyDown += (_, e) => {
            if (e.Key == Key.Escape) window.Close(Decision.Cancel);
        };
        return window.ShowDialog<Decision>(owner);
    }
}

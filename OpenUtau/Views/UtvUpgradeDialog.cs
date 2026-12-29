using System.IO;
using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.App.Controls;

namespace OpenUtau.App.Views;

internal sealed class UtvUpgradeDialog : WorkspaceToolView {
    internal enum Choice { Cancel, Upgrade, SaveNew }
    public Choice Result { get; private set; }

    public UtvUpgradeDialog(string source, string next) {
        Title = ThemeManager.GetString("utv.upgrade.title");
        Width = 500;
        var actions = new StackPanel { Classes = { "dialogActions" } };
        void Add(string key, Choice result, string role) {
            var button = new Button {
                Name = result.ToString(), Content = ThemeManager.GetString(key), Classes = { "dialogAction", role },
            };
            button.Click += (_, _) => { Result = result; Close(); };
            actions.Children.Add(button);
        }
        Add("button.cancel", Choice.Cancel, "text");
        Add("utv.upgrade.overwrite", Choice.Upgrade, "tonal");
        Add("utv.upgrade.keep", Choice.SaveNew, "primary");

        var filename = new TextBlock {
            Text = Path.GetFileName(next), FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        ToolTip.SetTip(filename, next);
        Content = new StackPanel {
            Spacing = 12,
            Children = {
                new TextBlock {
                    Text = string.Format(ThemeManager.GetString("utv.upgrade.warning"), Path.GetFileName(source)),
                    TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20, MaxLines = 5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                new StackPanel {
                    Spacing = 4, Children = {
                        new TextBlock { Classes = { "nextHint" }, Text = ThemeManager.GetString("utv.upgrade.location"),
                            TextWrapping = TextWrapping.Wrap },
                        filename,
                    },
                },
                actions,
            },
        };
    }
}

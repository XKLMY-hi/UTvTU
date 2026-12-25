using Avalonia.Controls;
using Avalonia.Media;
using OpenUtau.App.Controls;

namespace OpenUtau.App.Views;

internal sealed class ExitConfirmDialog : WorkspaceToolView {
    public MessageBox.MessageBoxResult Result { get; private set; } = MessageBox.MessageBoxResult.Cancel;

    public ExitConfirmDialog() {
        Title = ThemeManager.GetString("dialogs.exitsave.caption");
        Width = 400;
        var actions = new StackPanel { Classes = { "dialogActions" } };
        void Add(string key, MessageBox.MessageBoxResult result, string role) {
            var button = new Button { Content = ThemeManager.GetString(key), Classes = { "dialogAction", role } };
            button.Click += (_, _) => { Result = result; Close(); };
            actions.Children.Add(button);
        }
        Add("button.cancel", MessageBox.MessageBoxResult.Cancel, "text");
        Add("button.no", MessageBox.MessageBoxResult.No, "tonal");
        Add("button.yes", MessageBox.MessageBoxResult.Yes, "primary");
        Content = new StackPanel {
            Spacing = 22,
            Children = {
                new TextBlock { Text = ThemeManager.GetString("dialogs.exitsave.message"),
                    TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20 },
                actions
            }
        };
    }
}

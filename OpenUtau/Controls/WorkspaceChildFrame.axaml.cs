using Avalonia.Controls;
using Avalonia.Interactivity;

namespace OpenUtau.App.Controls;

/// <summary>The child owns only its frame. Returning the editor uses the same close,
/// layout flush and reattachment path as the native window close button.</summary>
public partial class WorkspaceChildFrame : UserControl {
    public WorkspaceChildFrame() => InitializeComponent();

    public Control? Body {
        get => BodyHost.Content as Control;
        set => BodyHost.Content = value;
    }

    public bool CanDock {
        get => DockEditor.IsVisible;
        set => DockEditor.IsVisible = value;
    }

    void Dock(object? sender, RoutedEventArgs e) {
        if (!CanDock) return;
        e.Handled = true;
        (TopLevel.GetTopLevel(this) as Window)?.Close();
    }
}

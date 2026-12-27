using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace OpenUtau.App.Views;

public partial class ToolWorkspaceView : UserControl {
    public Action<string>? Navigate;
    public Action? ReturnToEditor;
    public ToolWorkspaceView() {
        InitializeComponent();
    }
    void OnNavigate(object? sender, RoutedEventArgs e) { if (sender is Button { Tag: string page }) Navigate?.Invoke(page); }
    void OnBack(object? sender, RoutedEventArgs e) => ReturnToEditor?.Invoke();
    public void ShowPage(string page, bool fromHome = false) {
        BackButton[!Button.ContentProperty] = new DynamicResourceExtension(fromHome ? "studio.backhome" : "workspace.return");
        DsTab.IsVisible = RenderTitle.IsVisible = page == "render";
        SingersTab.IsVisible = PackagesTab.IsVisible = page != "render";
        RenderContent.IsVisible = page == "render";
        ResourceContent.IsVisible = page != "render";
        SingersContent.IsVisible = page == "singers";
        PackagesContent.IsVisible = page == "packages";
        SingersTab.Classes.Set("selected", page == "singers");
        PackagesTab.Classes.Set("selected", page == "packages");
    }
    public void SetContent(string page, Control content) {
        switch (page) {
            case "render": RenderContent.Content = content; break;
            case "singers": SingersContent.Content = content; break;
            default: PackagesContent.Content = content; break;
        }
    }
    public void SetJobStatus(string? status) => JobStatus.Text = status;
    public void SetEditingEnabled(bool enabled) {
        ResourceContent.IsEnabled = enabled;
        DsTab.IsEnabled = enabled;
    }
    public void ReleaseContents() { RenderContent.Content = SingersContent.Content = PackagesContent.Content = null; }
}

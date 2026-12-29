using System.Threading.Tasks;
using Avalonia.Interactivity;
using OpenUtau.App.Commands;
using OpenUtau.App.ViewModels;

namespace OpenUtau.App.Views {
    public partial class MainWindow : IWorkspaceWindowCommands {
        void IWorkspaceWindowCommands.SwitchTo(AppSurface surface) => RequestView(surface);
        void IWorkspaceWindowCommands.RenameSelectedTrack() => ArrangementHeaders.RenameSelectedTrack();
        void IWorkspaceWindowCommands.EditSelectedClip() {
            if (viewModel.TracksViewModel.SelectedParts.Count == 1 && viewModel.PianoRollNavigation.CanOpen)
                RequestView(AppSurface.PianoRoll);
        }
        void IWorkspaceWindowCommands.NewProject() => NewProject();
        void IWorkspaceWindowCommands.Open() => Open();
        Task IWorkspaceWindowCommands.SaveAs() => SaveAs();
        void IWorkspaceWindowCommands.Render() => OnMenuRender(this, new RoutedEventArgs());
        void IWorkspaceWindowCommands.ToggleMixer() => OnMenuMixer(this, new RoutedEventArgs());
        void IWorkspaceWindowCommands.ToggleMixerWindow() => ToggleMixerWindow();
        void IWorkspaceWindowCommands.ToggleFullScreen() => OnMenuFullScreen(this, new RoutedEventArgs());
        void IWorkspaceWindowCommands.ShowShortcutOverview() => ShortcutOverviewWindow.Open(this);
        void IWorkspaceWindowCommands.PlayOrPause() => PlayOrPause();
        void IWorkspaceWindowCommands.CloseOverlay() => CloseOverlay();
        void IWorkspaceWindowCommands.QuitApplication() => QuitApplication();
    }
}

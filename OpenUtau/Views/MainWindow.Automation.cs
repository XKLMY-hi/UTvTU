using System.Linq;
using Avalonia;
using Avalonia.Interactivity;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    void SetupAutomation() {
        AutomationDock.Closed += () => {
            ArrangeAutomation.Classes.Remove("selected");
            AutomationDock.LayoutUpdated -= AlignAutomation;
            ArrangeStudioDock();
        };
    }

    void AlignAutomation(object? sender, System.EventArgs args) {
        if (!AutomationDock.IsEffectivelyVisible) return;
        if (ArrangementArea.TranslatePoint(default, AutomationDock) is { } origin)
            AutomationDock.Align(origin.X, MainLayout.Bounds.Height);
    }

    internal void EditTrackAutomation(UTrack target, AutomationParameter parameter) {
        if (!DocManager.Inst.Project.tracks.Contains(target)) return;
        if (!AutomationDock.IsVisible) AutomationDock.LayoutUpdated += AlignAutomation;
        AutomationDock.Edit(target, parameter);
        ArrangeStudioDock();
        if (!viewModel.ViewSwitcher.ShowTimeline) SwitchToView(OpenUtau.App.ViewModels.AppSurface.Workspace);
        ArrangeAutomation.Classes.Set("selected", true);
        AlignAutomation(null, System.EventArgs.Empty);
    }

    void ToggleAutomation(object? sender, RoutedEventArgs e) {
        if (AutomationDock.IsVisible) {
            AutomationDock.Dismiss();
            return;
        }
        var tracks = viewModel.TracksViewModel;
        var all = tracks.Project.tracks;
        var active = tracks.SelectedTracks.FirstOrDefault(all.Contains) ??
            tracks.SelectedParts.Select(p => all.ElementAtOrDefault(p.trackNo)).FirstOrDefault() ??
            all.FirstOrDefault();
        if (active != null) EditTrackAutomation(active, active.Automation.Volume.Count == 0 &&
            active.Automation.Pan.Count != 0 ? AutomationParameter.Pan : AutomationParameter.Volume);
    }
}

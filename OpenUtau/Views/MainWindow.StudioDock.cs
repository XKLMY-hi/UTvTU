using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    const double DockBarHeight = 35;
    bool dockFocusRequested;
    bool arrangingDock;
    bool restorePianoAfterMixer;
    bool? lastExpansion;
    double automaticDockFraction;

    void SetupStudioDock() {
        MainLayout.SizeChanged += (_, _) => ArrangeStudioDock();
        ClipPane.SizeChanged += (_, _) => FitClipEditor();
        LibraryPanelSplitter.DragCompleted += (_, _) => ArrangeStudioDock();
        StudioDockSplitter.PropertyChanged += (_, change) => {
            if (change.Property == PanelSplitter.PanelHeightProperty && StudioDockSplitter.IsVisible)
                SetDockHeight(StudioDockSplitter.PanelHeight);
        };
        StudioDockSplitter.DragCompleted += (_, _) => {
            var split = StudioDockSplitter;
            Preferences.Default.PanelLayout.EditorDockHeight =
                Math.Abs(split.Target - Math.Min(split.MaxAllowed(), split.DefaultWidth)) < 1 ? 0 : split.Target;
            viewModel.PersistPanelLayout();
        };
        var views = viewModel.ViewSwitcher;
        var contentMotion = new WorkspaceMotion(DockContent, MotionKind.Pane);
        views.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(ViewSwitcherState.ShowClip) && !views.ShowClip) PauseClipInput();
            if (e.PropertyName == nameof(ViewSwitcherState.ShowContext)) {
                ArrangeStudioDock();
                UpdateDockTitle();
                if (views.ShowWorkspace || Home != null || preferencesPage.Active || toolsPage.Active)
                    contentMotion.Finish();
                else contentMotion.Enter(MotionOrigin.Capture(this, MotionOrigin.Bottom));
            }
        };
        viewModel.PianoRollNavigation.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(PianoRollNavigationViewModel.CurrentPart)) UpdateDockTitle();
        };
        ArrangeStudioDock();
        UpdateDockTitle();
    }

    void SetDockHeight(double value) {
        var views = viewModel.ViewSwitcher;
        if (!views.ShowTimeline || views.ShowWorkspace || value < DockBarHeight) return;
        var row = MainLayout.RowDefinitions[4];
        if (!row.Height.IsAbsolute || Math.Abs(row.Height.Value - value) >= .5)
            row.Height = new GridLength(value);
    }

    void ArrangeStudioDock() {
        if (arrangingDock || shellDisposed) return;
        arrangingDock = true;
        try {
            var views = viewModel.ViewSwitcher;
            var split = StudioDockSplitter;
            double height = MainLayout.Bounds.Height;
            double lanes = AutomationDock.IsVisible ? Math.Clamp(height * .32, 86, 156) : 0;
            double available = height - lanes;
            bool open = !views.ShowWorkspace;
            // Pick a default on first open. Changing tabs must never resize
            // the arrangement or reset the vertical position of its tracks.
            if (!open) automaticDockFraction = 0;
            else if (automaticDockFraction == 0) automaticDockFraction = views.ShowMixer ? .58 : .55;
            // The 44 DIP toolbar and 7 DIP splitter are outside the two panes.
            bool narrow = available < 44 + 7 + split.CenterMin + split.Min;
            bool full = open && (dockFocusRequested || narrow);
            double clipWidth = clipEditor is InstrumentDialog ? 710 : 640;
            views.SetClipSpace(MainLayout.Bounds.Width < clipWidth + 32 + viewModel.LibraryPanel.Width);
            views.SetExpanded(full);
            var rows = MainLayout.RowDefinitions;
            rows[1].Height = full ? new GridLength(0) : GridLength.Star;
            StudioDockActions.IsVisible = open;
            StudioFocusButton.IsVisible = !narrow;
            DetachViewButton.IsVisible = !views.ShowContext && !views.ShowClip && views.Chrome.ShowDetachButton;
            split.IsVisible = open && !full;
            if (split.IsVisible) {
                double saved = Preferences.Default.PanelLayout.EditorDockHeight;
                split.DefaultWidth = Math.Max(split.Min, Math.Round(available * automaticDockFraction));
                split.Target = double.IsFinite(saved) && saved >= split.Min ? Math.Min(saved, split.Max) : split.DefaultWidth;
                split.UpdateEffective();
                SetDockHeight(split.PanelHeight >= split.Min ? split.PanelHeight : split.Min);
            } else {
                rows[4].Height = full ? GridLength.Star : new GridLength(DockBarHeight);
            }
            if (lastExpansion != full) {
                lastExpansion = full;
                string tip = full ? "studio.dock.restore" : "studio.dock.focus";
                StudioFocusButton[!ToolTip.TipProperty] = new DynamicResourceExtension(tip);
                StudioFocusButton[!AutomationProperties.NameProperty] = new DynamicResourceExtension(tip);
                StudioFocusGlyph[!Avalonia.Controls.Shapes.Path.DataProperty] = new DynamicResourceExtension(
                    full ? "next-icon-zoom-out" : "next-icon-dock-focus");
            }
        } finally {
            arrangingDock = false;
        }
    }

    void UpdateDockTitle() {
        if (shellDisposed) return;
        var views = viewModel.ViewSwitcher;
        var project = DocManager.Inst.Project;
        var part = views.ShowClip ? (OpenUtau.Core.Ustx.UPart?)ClipTarget : viewModel.PianoRollNavigation.CurrentPart;
        bool hasPart = (views.ShowPianoRoll || views.ShowClip) && part != null && project.parts.Contains(part) &&
            (uint)part.trackNo < (uint)project.tracks.Count;
        StudioDockCrumb.IsEnabled = hasPart;
        if (hasPart) {
            var track = project.tracks[part!.trackNo];
            StudioDockText.Text = $"{track.TrackNo + 1:00}   {track.TrackName}   /   {part.DisplayName}";
        } else if (views.ShowClip) {
            StudioDockText.Text = ThemeManager.GetString(ClipTarget == null ? "studio.dock.newMidi" : "studio.dock.detached");
        } else if (views.ShowMixer) {
            StudioDockText.Text = string.Format(ThemeManager.GetString("studio.dock.trackcount"), project.tracks.Count);
        } else {
            StudioDockText.Text = views.ShowContext ? "" : ThemeManager.GetString("studio.dock.hint");
        }
    }

    void OnDockFocus(object? sender, RoutedEventArgs e) {
        dockFocusRequested = !dockFocusRequested;
        ArrangeStudioDock();
    }

    void OnDockLocate(object? sender, RoutedEventArgs e) {
        var views = viewModel.ViewSwitcher;
        var part = views.ShowClip ? (OpenUtau.Core.Ustx.UPart?)ClipTarget : viewModel.PianoRollNavigation.CurrentPart;
        if (part == null || (!views.ShowPianoRoll && !views.ShowClip)) return;
        dockFocusRequested = false;
        ArrangeStudioDock();
        if (!viewModel.ViewSwitcher.ShowTimeline) SwitchToView(AppSurface.Workspace);
        // Re-read the viewport after restoring a split, without reloading the clip.
        Dispatcher.UIThread.Post(() => {
            if (shellDisposed || !DocManager.Inst.Project.parts.Contains(part)) return;
            var tracks = viewModel.TracksViewModel;
            tracks.TickOffset = Math.Clamp(part.position - tracks.ViewportTicks * .12, 0, tracks.HScrollBarMax);
            tracks.TrackOffset = Math.Clamp(part.trackNo - (tracks.ViewportTracks - 1) / 2, 0, tracks.VScrollBarMax);
            tracks.DeselectParts();
            tracks.SelectPart(part);
        }, DispatcherPriority.Loaded);
    }

    void CloseStudioDock() {
        dockFocusRequested = false;
        if (viewModel.ViewSwitcher.ShowContext) {
            contextTool?.RequestClose();
            return;
        }
        // Collapse is navigation. The editor's Cancel/Escape and replacement
        // paths own draft disposal and ask before dropping pending edits.
        SwitchToView(AppSurface.Workspace);
    }

    void ReturnFromMixer() {
        if (resumeClipAfterMixer && clipEditor != null) {
            resumeClipAfterMixer = false;
            SwitchToView(beforeClipMixer);
            RevealClipEditor();
            return;
        }
        bool resume = restorePianoAfterMixer && pianoRoll != null && pianoRollWindow == null &&
            viewModel.PianoRollNavigation.CurrentPart != null;
        SwitchToView(resume ? AppSurface.PianoRoll : AppSurface.Workspace);
        if (resume) pianoRoll?.Focus();
    }
}

using System;
using System.Linq;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Views;

public partial class InstrumentDialog {
    static readonly int[] SwingChoices = { 50, 54, 58, 62, 67, 70 };
    bool updatingSteps;

    void SetupDrums() {
        Beats.Initialize(draft, project.resolution);
        Beats.Edited += RefreshDraft;
        Beats.PlayRequested += ToggleMix;
        Beats.Hit += (key, velocity) => {
            if (plugin == null || busy || Recording) return;
            MonitorKey(new PlayedKey(key, velocity, DrumPattern.Channel));
            MonitorKey(new PlayedKey(key, 0, DrumPattern.Channel));
        };
        StepView.Click += (_, _) => ShowDrums();
        StepBack.Click += (_, _) => PageDrums(-1);
        StepNext.Click += (_, _) => PageDrums(1);
        StepFiles.Click += (_, _) => {
            filesVisible = true;
            SwitchView(true);
        };
        StepCopy.Click += (_, _) => {
            if (draft.IsEditing || mixCancellation != null) return;
            Beats.Pattern.Duplicate();
            RefreshDraft();
            Beats.Focus();
        };
        SwingAmount.ItemsSource = SwingChoices.Select(n => n + "%").ToArray();
        SwingAmount.SelectedIndex = 0;
        SwingAmount.SelectionChanged += (_, _) => {
            if (updatingSteps || draft.IsEditing || SwingAmount.SelectedIndex < 0) return;
            Beats.Pattern.SetSwing(SwingChoices[SwingAmount.SelectedIndex]);
            RefreshDraft();
        };
    }

    void ShowDrums() {
        if (!StepView.IsVisible || Recording || !CommitGrid() || draft.IsEditing) return;
        Piano.ReleaseKeys();
        RollTools.IsVisible = RollSurface.IsVisible = Notes.IsVisible = ListTools.IsVisible = false;
        RecordBar.IsVisible = false;
        Beats.IsVisible = SwingBar.IsVisible = StepTools.IsVisible = true;
        RefreshFileTools();
        RecordView.Classes.Set("primary", false);
        RollView.Classes.Set("primary", false);
        ListView.Classes.Set("primary", false);
        StepView.Classes.Set("primary", true);
        RefreshDraft();
        ShowHint();
        Beats.Focus();
    }

    void HideDrums() {
        Beats.IsVisible = StepTools.IsVisible = SwingBar.IsVisible = false;
        RefreshFileTools();
        StepView.Classes.Set("primary", false);
    }

    void PageDrums(int amount) {
        if (mixCancellation != null || draft.IsEditing) return;
        Beats.Pattern.Navigate(Beats.Pattern.Page + amount);
        RefreshDrums();
        Beats.Focus();
    }

    void RefreshDrums() {
        if (!Beats.IsVisible) return;
        var pattern = Beats.Pattern;
        pattern.Refresh();
        StepPage.Text = (pattern.Page + 1).ToString("00");
        StepBack.IsEnabled = pattern.Page > 0;
        StepNext.IsEnabled = pattern.CanNavigate(pattern.Page + 1);
        StepCopy.IsEnabled = pattern.CanCopy;
        updatingSteps = true;
        try { SwingAmount.SelectedIndex = Array.IndexOf(SwingChoices, pattern.Swing); }
        finally { updatingSteps = false; }
        Beats.InvalidateVisual();
    }

    void MoveCursor(double? tick) {
        Piano.Playhead = tick;
        if (Beats.IsVisible) Beats.Follow(tick);
    }
}

using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;

namespace OpenUtau.App.Controls;

public partial class PianoRoll {
    static readonly int[] StepSwings = [50, 54, 58, 62, 67, 70];
    DrumScore? steps;
    bool settingSwing;
    bool writingSteps;

    void SetupSteps() {
        StepSwing.ItemsSource = StepSwings.Select(n => $"{n}%").ToArray();
        StepGrid.Edited += CommitSteps;
        StepGrid.PlayRequested += () => ViewModel.PlaybackViewModel?.PlayOrPause();
        StepGrid.Hit += AuditionHit;
    }

    async void AuditionHit(int key, int velocity) {
        if (steps?.Target is not { Current: true } target || !target.Roll.PlayTone) return;
        using var note = PlaybackManager.Inst.PressInstrumentKey(target.Project, target.Track, key, velocity, DrumPattern.Channel);
        if (note != null) await Task.Delay(120);
    }

    internal void OpenSteps(object? sender, RoutedEventArgs args) {
        args.Handled = true;
        if (IsTaking || InstrumentEditTarget.Capture(ViewModel.NotesViewModel) is not { } target) return;
        CloseScoreRecorder();
        CancelActiveInput();
        int tick = Math.Max(0, DocManager.Inst.playPosTick - target.Part.position);
        if (tick >= target.Part.Duration) tick = Math.Max(0, (int)target.Roll.TickOffset);
        ShowSteps(tick / (Math.Max(1, target.Project.resolution / 4) * DrumPattern.Steps));
        StepGrid.Focus();
    }

    void ShowSteps(int page, int swing = 50) {
        if (disposed || InstrumentEditTarget.Capture(ViewModel.NotesViewModel) is not { } target) {
            HideSteps();
            return;
        }
        steps = new DrumScore(target, page, swing);
        var pattern = steps.Pattern;
        StepGrid.BindScore(steps);
        StepPanel.IsVisible = true;
        StepNumber.Text = (pattern.Page + 1).ToString("00");
        PrevSteps.IsEnabled = pattern.Page > 0;
        NextSteps.IsEnabled = pattern.CanNavigate(pattern.Page + 1);
        CopySteps.IsEnabled = pattern.CanCopy;
        settingSwing = true;
        try { StepSwing.SelectedIndex = Array.IndexOf(StepSwings, pattern.Swing); }
        finally { settingSwing = false; }
        StepGrid.Follow(DocManager.Inst.playPosTick - target.Part.position);
    }

    void HideSteps() {
        if (steps == null) return;
        steps = null;
        StepGrid.BindScore(null);
        StepPanel.IsVisible = false;
    }

    void BackToKeys(object? sender, RoutedEventArgs args) {
        HideSteps();
        Focus();
        args.Handled = true;
    }

    void CommitSteps() {
        if (steps is not { } current) return;
        writingSteps = true;
        try { current.Commit(); }
        finally { writingSteps = false; }
        ShowSteps(current.Pattern.Page, current.Pattern.Swing);
    }

    void NavigateSteps(object? sender, RoutedEventArgs args) {
        if (steps is not { } current || current.Draft.IsEditing) return;
        int page = current.Pattern.Page;
        if (sender == CopySteps) {
            writingSteps = true;
            try { if (current.CopyPage()) page++; }
            finally { writingSteps = false; }
        } else page += sender == NextSteps ? 1 : -1;
        if (current.Pattern.CanNavigate(page)) ShowSteps(page, current.Pattern.Swing);
        StepGrid.Focus();
        args.Handled = true;
    }

    void SwingChanged(object? sender, SelectionChangedEventArgs args) {
        if (settingSwing || steps is not { } current || current.Draft.IsEditing || StepSwing.SelectedIndex < 0) return;
        current.Pattern.SetSwing(StepSwings[StepSwing.SelectedIndex]);
        CommitSteps();
        StepGrid.Focus();
    }

    void StepDocumentChanged(UCommand cmd) {
        if (writingSteps || steps is not { } view) return;
        if (cmd is LoadProjectNotification or LoadPartNotification || !view.Target.Roll.IsInstrument ||
                !view.Target.Project.parts.Contains(view.Target.Part)) {
            HideSteps();
        } else if (cmd is SetPlayPosTickNotification play) {
            StepGrid.Follow(play.playPosTick - view.Target.Part.position);
        } else if (cmd is CommandHistoryChangedNotification) {
            // A command can arrive before the document has closed the edit
            // group. Rebind after undo/redo without keeping stale hit objects.
            Dispatcher.UIThread.Post(() => {
                if (view == steps && !view.Target.Current) ShowSteps(view.Pattern.Page, view.Pattern.Swing);
            });
        }
    }
}

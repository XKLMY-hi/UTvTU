using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.UTVocal;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Controls;

public partial class PianoRoll {
    UTVSinger? checkedBank;
    string? runtimeProblem;
    int runtimeCheck;
    bool vocalStatusPending;

    void QueueVocalStatus() {
        if (vocalStatusPending) return;
        vocalStatusPending = true;
        Dispatcher.UIThread.Post(() => {
            vocalStatusPending = false;
            if (!disposed) RefreshVocalStatus();
        }, DispatcherPriority.Background);
    }

    internal void RefreshVocalStatus(bool recheckRuntime = false) {
        if (disposed) return;
        var part = ViewModel.NotesViewModel.Part;
        var bank = ActiveVoiceTrack(DocManager.Inst.Project, part)?.Singer as UTVSinger;
        if (recheckRuntime || !ReferenceEquals(checkedBank, bank)) {
            checkedBank = bank;
            runtimeProblem = null;
            int check = ++runtimeCheck;
            if (bank != null) _ = InspectRuntimeAsync(bank, check);
        }
        if (part == null || bank == null) {
            VocalProblemButton.IsVisible = false;
            return;
        }
        var problem = bank.FirstProblem(part);
        if (problem == null && runtimeProblem == null) {
            VocalProblemButton.IsVisible = false;
            return;
        }
        static string Text(string key, object? detail = null) =>
            string.Format(ThemeManager.GetString("studio.voice.problem." + key), detail);
        (string label, string hint) = problem?.Kind switch {
            UTVProblemKind.MissingVoice => (Text("voice", problem.Detail), Text("voiceHint")),
            UTVProblemKind.Duration => (Text("duration"), Text("durationHint", problem.Detail)),
            UTVProblemKind.NoteGroup => (Text("note"), Text("noteHint")),
            _ => (Text("runtime"), Text("runtimeHint", runtimeProblem)),
        };
        VocalProblemLabel.Text = label;
        AutomationProperties.SetName(VocalProblemButton, label);
        AutomationProperties.SetHelpText(VocalProblemButton, hint);
        ToolTip.SetTip(VocalProblemButton, hint);
        VocalProblemButton.IsVisible = true;
    }

    async Task InspectRuntimeAsync(UTVSinger bank, int check) {
        // Only probe the trusted component paths, never start the model on the UI thread.
        string? result;
        try {
            result = await Task.Run(() => UTVEngines.Inspect(bank.Capabilities.Version).RenderProblem);
        } catch (Exception error) {
            result = error.Message;
        }
        if (disposed || runtimeCheck != check || checkedBank != bank) return;
        runtimeProblem = result;
        RefreshVocalStatus();
    }

    void OnVocalProblem(object? sender, RoutedEventArgs args) {
        var notes = ViewModel.NotesViewModel;
        var part = notes.Part;
        if (part == null || ActiveVoiceTrack(DocManager.Inst.Project, part)?.Singer is not UTVSinger bank) return;
        args.Handled = true;
        if (bank.FirstProblem(part) is not { } issue) {
            if (runtimeProblem != null) MainWindow?.ShowEngineSettings();
            else RefreshVocalStatus();
            return;
        }
        var note = issue.NoteIndex < 0 ? null : part.notes.ElementAtOrDefault(issue.NoteIndex);
        // A new phrase can be queued between rendering the button and clicking it.
        if (note == null || (long)part.position + note.position != issue.ProjectTick) {
            QueueVocalStatus();
            return;
        }
        notes.SelectNote(note);
        DocManager.Inst.ExecuteCmd(new FocusNoteNotification(part, note));
    }
}

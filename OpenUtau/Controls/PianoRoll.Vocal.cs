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
    bool preparingVocal;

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
        var bank = ActiveVoiceTrack(DocManager.Inst.Project, part) is { UsesSinger: true, Singer: UTVSinger singer }
                ? singer : null;
        if (recheckRuntime || !ReferenceEquals(checkedBank, bank)) {
            checkedBank = bank;
            runtimeProblem = null;
            preparingVocal = false;
            int check = ++runtimeCheck;
            if (bank != null) _ = InspectRuntimeAsync(bank, check);
        }
        if (part == null || bank == null) {
            VocalPreparing.IsVisible = false;
            VocalProblemButton.IsVisible = false;
            return;
        }
        var problem = bank.FirstProblem(part);
        VocalPreparing.IsVisible = preparingVocal && problem == null && runtimeProblem == null;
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
        bool Current() => !disposed && runtimeCheck == check && checkedBank == bank &&
            ActiveVoiceTrack(DocManager.Inst.Project, ViewModel.NotesViewModel.Part) is { UsesSinger: true } source && source.Singer == bank;
        string? result;
        try {
            result = await Task.Run(() => UTVEngines.Inspect(bank.Capabilities.Version).RenderProblem);
            // Drawing the first note is often followed by an immediate play. Get the
            // model ready in parallel with editing, without synthesising a dummy phrase.
            if (result == null && Current() && Core.Util.Preferences.Default.PreRender &&
                    !PlaybackManager.Inst.IsRecording && !PlaybackManager.Inst.PlayingMaster) {
                preparingVocal = true;
                RefreshVocalStatus();
                await bank.PrepareAsync();
            }
        } catch (Exception error) {
            result = error.Message;
        }
        if (!Current()) return;
        preparingVocal = false;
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

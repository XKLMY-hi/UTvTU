using System;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    bool CanEditAudio(UWavePart wave) => !shellDisposed && !DocManager.Inst.HasOpenUndoGroup &&
        !PlaybackManager.Inst.IsRecording && wave.instrument == null && !wave.Missing &&
        DocManager.Inst.Project.parts.Contains(wave);

    void ApplyAudioCommands(string title, UCommand[] commands) {
        if (commands.Length == 0) return;
        var doc = DocManager.Inst;
        doc.StartUndoGroup(title);
        try {
            foreach (var command in commands) doc.ExecuteCmd(command);
        } finally {
            doc.EndUndoGroup();
        }
    }

    async Task EditAudioClip(UPart part) {
        if (part is not UWavePart wave || !CanEditAudio(wave)) return;
        if (!await CanOpenClip(wave) || !CanEditAudio(wave)) return;
        try {
            var dialog = new AudioClipDialog(wave) { Commit = CommitAudioDraft };
            await dialog.ShowDialog(this);
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }

    // Apply before dismissing the control. A subsequent save, export or
    // project switch must observe the undo group in its entirety.
    bool CommitAudioDraft(AudioClipDialog dialog) {
        var doc = DocManager.Inst;
        var wave = dialog.SourceClip;
        if (dialog.Result is not { } result || !CanEditAudio(wave) || !dialog.StillValid) return false;
        if (dialog.Prepared is { } prepared) {
            ApplyAudioCommands("studio.audio.edit", [new ReplacePartCommand(doc.Project, wave, prepared)]);
            var tracks = viewModel.TracksViewModel;
            tracks.DeselectParts();
            tracks.SelectPart(prepared);
        } else if (result != (wave.audio?.GainDb ?? 0, wave.audio?.Reverse ?? false)) {
            ApplyAudioCommands("studio.audio.edit", [
                new SetAudioClipCommand(doc.Project, wave, result.GainDb, result.Reverse),
            ]);
        }
        return true;
    }

    async Task CrossfadeAudio(UPart part) {
        if (part is not UWavePart wave || !CanEditAudio(wave)) return;
        var commands = AudioClipActions.Crossfade(DocManager.Inst.Project, wave, viewModel.TracksViewModel.SelectedParts);
        if (commands.Length == 0) {
            await MessageBox.Show(this, ThemeManager.GetString("studio.audio.overlap"),
                ThemeManager.GetString("studio.audio.crossfade"), MessageBox.MessageBoxButtons.Ok);
            return;
        }
        ApplyAudioCommands("studio.audio.crossfade", commands);
    }

    async Task SplitAudio(UWavePart wave, int tick) {
        if (!CanEditAudio(wave)) return;
        try {
            var commands = AudioClipActions.Split(DocManager.Inst.Project, wave, tick);
            ApplyAudioCommands("context.part.split", commands);
            var tracks = viewModel.TracksViewModel;
            tracks.DeselectParts();
            tracks.SelectPart(((AddPartCommand)commands[^1]).part);
        } catch (InvalidOperationException error) when (error.Message.StartsWith("section.", StringComparison.Ordinal)) {
            await MessageBox.Show(this, ThemeManager.GetString(error.Message),
                ThemeManager.GetString("context.part.split"), MessageBox.MessageBoxButtons.Ok);
        } catch (Exception error) {
            await MessageBox.ShowError(this, error);
        }
    }
}

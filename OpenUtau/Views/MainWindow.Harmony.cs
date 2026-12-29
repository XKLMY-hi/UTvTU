using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    internal async Task CreateHarmonyAsync(PianoRoll editor) {
        if (shellDisposed || ToolDialogHost.HasDialogs || renderTool?.IsRendering == true ||
                editor != pianoRoll || PlaybackManager.Inst.IsRecording) return;
        var doc = DocManager.Inst;
        var project = doc.Project;
        var notes = editor.ViewModel.NotesViewModel;
        if (notes.Part is not { } source) return;
        bool Current() => !shellDisposed && editor == pianoRoll && project == doc.Project &&
            notes.Part == source && project.parts.Contains(source) && (uint)source.trackNo < project.tracks.Count &&
            !doc.HasOpenUndoGroup && !PlaybackManager.Inst.IsRecording;
        try {
            FinishPartEdit();
            editor.CancelActiveInput();
            if (!Current()) return;
            var selected = notes.Selection.ToArray();
            // Decide about local text before taking a copy or creating a track.
            if (!await ResolveLyrics(DraftPurpose.Replace) || !Current()) return;
            var revision = doc.Revision;
            var dialog = new HarmonyDialog(project, source, selected);
            await dialog.ShowDialog(this);
            if (dialog.AcceptedName == null || dialog.Proposal is not { } plan ||
                    shellDisposed || project != doc.Project) return;
            if (!Current() || revision != doc.Revision || !plan.IsCurrent) {
                await MessageBox.Show(this, ThemeManager.GetString("harmony.stale"),
                    ThemeManager.GetString("harmony.create"), MessageBox.MessageBoxButtons.Ok);
                return;
            }

            var (track, part) = plan.Create(dialog.AcceptedName);
            doc.StartUndoGroup("harmony.create", deferValidate: true);
            try {
                doc.ExecuteCmd(new AddTrackCommand(project, track));
                doc.ExecuteCmd(new AddPartCommand(project, part));
            } catch {
                doc.RollBackUndoGroup();
                throw;
            } finally {
                doc.EndUndoGroup();
            }
            if (shellDisposed || project != doc.Project || !project.parts.Contains(part)) return;
            viewModel.TracksViewModel.DeselectParts();
            viewModel.TracksViewModel.SelectPart(part);
            await OpenPianoRollPartAsync(part, part.position + part.notes.Min!.position);
            await Dispatcher.UIThread.InvokeAsync(() => {
                if (!shellDisposed && project == doc.Project && editor == pianoRoll &&
                        notes.Part == part && project.parts.Contains(part))
                    notes.Reference.Choose(VocalReferenceMode.Track, plan.Lead);
            }, DispatcherPriority.Loaded);
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }
}

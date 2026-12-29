using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.App.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using ReactiveUI;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    internal async Task<bool> PreparePitchEditAsync(PianoRoll editor) {
        bool Ready() => !shellDisposed && editor == pianoRoll && !ToolDialogHost.HasDialogs &&
            renderTool?.IsRendering != true && !PlaybackManager.Inst.IsRecording;
        if (!Ready()) return false;
        FinishPartEdit();
        editor.CancelActiveInput();
        return await ResolveLyrics(DraftPurpose.Replace) && Ready();
    }

    internal async Task EditVocalVersionsAsync(PianoRoll editor) {
        if (shellDisposed || editor != pianoRoll || ToolDialogHost.HasDialogs ||
                renderTool?.IsRendering == true || PlaybackManager.Inst.IsRecording) return;
        var doc = DocManager.Inst;
        var project = doc.Project;
        var model = editor.ViewModel.NotesViewModel;
        if (model.Part is not { } part) return;
        bool Current() => !shellDisposed && editor == pianoRoll && project == doc.Project && model.Part == part &&
            project.parts.Contains(part) && !doc.HasOpenUndoGroup && !PlaybackManager.Inst.IsRecording;
        try {
            FinishPartEdit();
            editor.CancelActiveInput();
            var selection = model.Selection.ToArray();
            if (!Current() || !await ResolveLyrics(DraftPurpose.Replace) || !Current()) return;
            var revision = doc.Revision;
            var versions = part.VocalTakes;
            bool Valid() => Current() && doc.Revision == revision && versions == part.VocalTakes;
            void Commit(string operation, IReadOnlyList<UCommand> commands) {
                if (!Valid()) throw new InvalidOperationException("takes.stale");
                doc.StartUndoGroup(operation, deferValidate: true);
                try {
                    foreach (var command in commands) doc.ExecuteCmd(command);
                } catch {
                    doc.RollBackUndoGroup();
                    throw;
                } finally {
                    doc.EndUndoGroup();
                }
                revision = doc.Revision;
                versions = part.VocalTakes;
            }

            var dialog = new VocalVersionsDialog(project, part, selection, Valid, Commit);
            await dialog.ShowDialog(this);
            if (dialog.Restored is { } notes && Valid() && model.Selection.Select(notes))
                MessageBus.Current.SendMessage(new NotesSelectionEvent(model.Selection));
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }
}

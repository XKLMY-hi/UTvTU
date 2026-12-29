using System;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    void SetupChords() {
        ChordBar.Activated += (tick, item, edit) => {
            if (item == null || edit) _ = EditChordsAsync(tick, useSelection: false);
            else AuditionRange(item.Start, item.End);
        };
        ArrangeHeader.SizeChanged += (_, e) => {
            double width = e.NewSize.Width;
            ArrangeActions.Spacing = width < 520 ? 3 : 8;
            ArrangeSnapLabel.IsVisible = width >= 520;
            ArrangeZoomReset.IsVisible = width >= 430;
            ChordTitle.IsVisible = width >= 365;
        };
    }

    void RefreshChords(DocManager doc) {
        var project = doc.Project;
        var chart = project.Harmony;
        int key = Math.Clamp(project.key, 0, 11);
        ChordHeader.IsVisible = ChordBar.IsVisible = chart.Events.Count > 0;
        ChordBar.Update(chart, key, doc.rangeStartTick, doc.rangeEndTick);
        string pitch = ChordSymbols.Pitch(key, ChordSymbols.PreferFlats(key, chart.Scale));
        ChordKey.Text = pitch + (chart.Scale == UScaleMode.Major ? "" : "m");
        ChordScale.Text = $"{ChordDialog.Text("title")}    {pitch}  {ChordDialog.Text(chart.Scale.ToString())}";
    }

    void AddChordMenuItem(int tick) {
        viewModel.TimelineContextMenuItems.Add(new MenuItemViewModel {
            Header = ChordDialog.Text("dialog"),
            Command = ReactiveCommand.CreateFromTask(() => EditChordsAsync(tick)),
        });
    }

    void OpenChords(object? sender, RoutedEventArgs args) => _ = EditChordsAsync(DocManager.Inst.playPosTick);

    internal async Task EditChordsAsync(int tick, bool useSelection = true) {
        if (shellDisposed || ToolDialogHost.HasDialogs || renderTool?.IsRendering == true ||
                PlaybackManager.Inst.IsRecording) return;
        var doc = DocManager.Inst;
        try {
            FinishPartEdit();
            pianoRoll?.CancelActiveInput();
            if (doc.HasOpenUndoGroup) return;
            var project = doc.Project;
            var revision = doc.Revision;
            var range = useSelection ? ChordRange.At(project, tick, doc.rangeStartTick, doc.rangeEndTick)
                : ChordRange.At(project, tick);
            var dialog = new ChordDialog(project, range);
            await dialog.ShowDialog(this);
            if (!dialog.Accepted || shellDisposed || project != doc.Project) return;
            if (revision != doc.Revision || doc.HasOpenUndoGroup || PlaybackManager.Inst.IsRecording) {
                await MessageBox.Show(this, ChordDialog.Text("stale"), dialog.Title!, MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (dialog.Changed) {
                var change = new SetHarmonyCommand(project, dialog.KeyIndex, dialog.Result);
                doc.StartUndoGroup("chords.undo");
                try { doc.ExecuteCmd(change); } finally { doc.EndUndoGroup(); }
            }
            if (dialog.SendToMidi && project == doc.Project) {
                var notes = range.ToMidi(dialog.Result);
                if (notes.Count != 0) await EditInstrumentAsync(null, start: range.Start, notes: notes);
            }
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }
}

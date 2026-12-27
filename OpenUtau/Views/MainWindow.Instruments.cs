using System;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using System.Threading;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    int instrumentStatusPending;

    // Commands are published before TimeAxis validation. Collapse simultaneous changes and
    // re-read the active project on the UI thread, never on the audio callback or in Render().
    void QueueInstrumentStatus() {
        if (shellDisposed || Interlocked.Exchange(ref instrumentStatusPending, 1) != 0) return;
        Dispatcher.UIThread.Post(() => {
            Interlocked.Exchange(ref instrumentStatusPending, 0);
            if (shellDisposed) return;
            var affected = InstrumentTiming.StaleClips(DocManager.Inst.Project);
            partsCanvas.ShowTimingWarnings(affected.ToHashSet());
            FrozenTimingButton.IsVisible = affected.Count > 0;
            if (affected.Count > 0)
                FrozenTimingText.Text = string.Format(ThemeManager.GetString("instrument.timing.pending"), affected.Count);
        }, DispatcherPriority.Background);
    }

    internal async Task CopyMelodyAsync(UPart part) {
        var project = DocManager.Inst.Project;
        if (shellDisposed || ToolDialogHost.IsBlocking || renderTool?.IsRendering == true ||
                !project.parts.Contains(part) || part is not (UVoicePart or UWavePart { instrument: not null })) return;
        try {
            FinishPartEdit();
            pianoRoll?.CancelActiveInput();
            if (DocManager.Inst.HasOpenUndoGroup || !project.parts.Contains(part)) return;
            var notes = part is UVoicePart song ? InstrumentMelody.FromVoice(song)
                : InstrumentMelody.TopLine((UWavePart)part);
            if (notes.Count == 0) {
                await MessageBox.Show(this, ThemeManager.GetString("studio.melody.empty"),
                    ThemeManager.GetString("studio.melody.title"), MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (part is UVoicePart) {
                await EditInstrumentAsync(null, start: part.position, notes: notes);
            } else {
                var vocal = viewModel.StartVocalPart(null, false, part.position, notes, part.Duration);
                await OpenPianoRollPartAsync(vocal, vocal.position);
            }
        } catch (Exception error) {
            if (!shellDisposed) await MessageBox.ShowError(this, error);
        }
    }

    async void OnRefreshFrozen(object? sender, RoutedEventArgs e) {
        if (shellDisposed || ToolDialogHost.IsBlocking || renderTool?.IsRendering == true) return;
        FinishPartEdit();
        pianoRoll?.CancelActiveInput();
        var project = DocManager.Inst.Project;
        var affected = InstrumentTiming.StaleClips(project);
        if (affected.Count == 0) { QueueInstrumentStatus(); return; }
        await new InstrumentRefreshDialog(project, affected).ShowDialog(this);
    }
}

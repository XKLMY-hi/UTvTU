using System;
using System.Linq;
using System.Threading.Tasks;
using OpenUtau.Core.Ustx;
using System.Threading;
using Avalonia.Interactivity;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    int instrumentStatusPending;
    long nextInstrumentReadout;
    LiveInstrumentStatus lastInstrumentStatus;

    void UpdateInstrumentReadout() {
        if (shellDisposed || Environment.TickCount64 < nextInstrumentReadout) return;
        nextInstrumentReadout = Environment.TickCount64 + 400;
        var status = PlaybackManager.Inst.InstrumentStatus;
        if (status == lastInstrumentStatus) return;
        lastInstrumentStatus = status;
        bool problem = status.Failed > 0 || status.Underruns > 0;
        LiveInstrumentText.IsVisible = status.Count > 0 && !problem;
        LiveInstrumentAlert.IsVisible = problem;
        if (status.Count == 0) return;
        var label = problem ? LiveInstrumentAlert : LiveInstrumentText;
        string key = status.Failed > 0 ? "failed" : status.Underruns > 0 ? "late" :
            status.Loading > 0 ? "loading" : "ready";
        string Format(string suffix) => string.Format(ThemeManager.GetString("instrument.status." + key + suffix),
            status.Ready, status.Count, status.Failed, status.Underruns, status.Problem);
        label.Text = Format(string.Empty);
        ToolTip.SetTip(label, Format(".hint"));
    }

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
            var melody = part is UVoicePart polyphony && project.tracks[part.trackNo].IsInstrument
                ? InstrumentMelody.TopLine(polyphony) : null;
            var notes = part is UWavePart wave ? InstrumentMelody.TopLine(wave) : null;
            if ((melody?.notes.Count ?? notes?.Count ?? ((UVoicePart)part).notes.Count) == 0) {
                await MessageBox.Show(this, ThemeManager.GetString("studio.melody.empty"),
                    ThemeManager.GetString("studio.melody.title"), MessageBox.MessageBoxButtons.Ok);
                return;
            }
            if (melody != null) {
                if (viewModel.SetTrackSource(UTrackSound.Singer, null, part.position, score: melody) != null)
                    await OpenPianoRollPartAsync(melody, melody.position);
            } else if (part is UVoicePart voice) {
                await EditInstrumentAsync(null, start: part.position, copy: voice);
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

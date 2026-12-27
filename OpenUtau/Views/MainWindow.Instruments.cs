using System.Linq;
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

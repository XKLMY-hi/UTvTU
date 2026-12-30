using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Vst;

namespace OpenUtau.App.Controls;

public partial class PianoRoll {
    async void OpenScorePatch(object? sender, RoutedEventArgs args) {
        args.Handled = true;
        CancelActiveInput();
        if (MainWindow != null && InstrumentEditTarget.Capture(ViewModel.NotesViewModel) is { } target)
            await MainWindow.EditTrackPatchAsync(target.Track, target.Part);
    }

    async void TransferScoreMidi(object? sender, RoutedEventArgs args) {
        args.Handled = true;
        CancelActiveInput();
        if (InstrumentEditTarget.Capture(ViewModel.NotesViewModel) is not { } target) return;
        var owner = RootWindow;
        var tag = (sender as MenuItem)?.Tag as string;
        try {
            if (tag == "Export") {
                if (target.Part.notes.Count == 0) {
                    await MessageBox.Show(owner, ThemeManager.GetString("instrument.empty"),
                        ThemeManager.GetString("instrument.panel.export"), MessageBox.MessageBoxButtons.Ok);
                    return;
                }
                var path = await FilePicker.SaveFileAboutProject(owner, "instrument.panel.export", FilePicker.MIDI);
                if (path != null && !disposed && target.Current)
                    InstrumentScore.ToClip(target.Track, target.Part).ExportMidi(path, target.Project, target.Part.position);
                return;
            }
            if (!Enum.TryParse<InstrumentImportMode>(tag, out var mode)) return;
            var file = await FilePicker.OpenFileAboutProject(owner, "instrument.panel.midi", FilePicker.MIDI);
            if (file == null || disposed || !target.Current) return;
            var notes = await Task.Run(() => UInstrumentClip.ImportMidi(file, target.Project.resolution));
            if (disposed || !target.Current) return;
            if (!target.Write(notes, mode, "instrument.panel.midi"))
                await MessageBox.Show(owner, ThemeManager.GetString("instrument.empty"),
                    ThemeManager.GetString("instrument.panel.midi"), MessageBox.MessageBoxButtons.Ok);
        } catch (OperationCanceledException) { }
        catch (Exception error) {
            if (!disposed) await MessageBox.ShowError(owner, error);
        }
    }
}
